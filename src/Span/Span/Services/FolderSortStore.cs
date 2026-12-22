using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Span.Services;

/// <summary>
/// Issue #83: 폴더별 정렬 기억. 경로 → (정렬 기준, 방향)을 앱 데이터 폴더의 JSON 파일에 저장한다.
///
/// 저장 위치를 앱 쪽 파일로 택한 이유: 폴더 안(desktop.ini)에 쓰면 정렬만 바꿔도 사용자 폴더에
/// 파일이 생기고, 읽기 전용·네트워크 폴더에서는 아예 쓸 수 없다. 대신 이름을 바꾼 폴더의 항목은
/// 고아가 되며, 최대 개수(LRU)로 자연히 정리된다.
///
/// 스레드: 조회는 폴더 로딩 백그라운드 스레드에서 잠금 없이 이뤄진다(ConcurrentDictionary).
/// 기록·제거·저장은 _gate로 직렬화한다. 순수 C#(WinRT 없음) — 테스트 프로젝트에서 직접 컴파일한다.
/// </summary>
public sealed class FolderSortStore : IDisposable
{
    /// <summary>저장 가능한 정렬 기준. Location·Git은 Details 전용(다른 보기는 이름순으로 대체).</summary>
    public static readonly IReadOnlyCollection<string> KnownSortFields =
        new[] { "Name", "DateModified", "Size", "Type", "Location", "Git" };

    public const int DefaultCapacity = 1000;
    private const int FileVersion = 1;

    private sealed record Entry(string SortBy, bool Ascending, long Stamp);

    private readonly string _filePath;
    private readonly int _capacity;
    private readonly int _saveDelayMs;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly Timer _saveTimer;
    private long _stamp;
    private bool _dirty;
    private bool _disposed;

    public FolderSortStore(string filePath, int capacity = DefaultCapacity, int saveDelayMs = 1500)
    {
        _filePath = filePath;
        _capacity = Math.Max(1, capacity);
        _saveDelayMs = saveDelayMs;
        _saveTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public int Count => _entries.Count;

    /// <summary>
    /// 저장 키로 쓸 경로. 로컬 드라이브(C:\…)와 UNC(\\server\share…)만 허용하고, 끝의 \를 떼어 맞춘다
    /// (드라이브 루트는 "C:\" 유지). 압축 내부·원격(ftp:// 등)·상대 경로는 null — 저장하지 않는다.
    /// 디스크 I/O는 하지 않는다.
    /// </summary>
    public static string? NormalizeKey(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.Contains("://", StringComparison.Ordinal)) return null; // ftp/sftp/archive 등
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;

        bool isDrive = path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');
        bool isUnc = path.StartsWith(@"\\", StringComparison.Ordinal)
                     && !path.StartsWith(@"\\?\", StringComparison.Ordinal)
                     && !path.StartsWith(@"\\.\", StringComparison.Ordinal);
        if (!isDrive && !isUnc) return null;

        var key = path.Replace('/', '\\');
        if (isDrive && key.Length == 3) return char.ToUpperInvariant(key[0]) + @":\";
        key = key.TrimEnd('\\');
        if (isDrive) key = char.ToUpperInvariant(key[0]) + key.Substring(1);
        if (isUnc && key.Length <= 2) return null;
        return key;
    }

    public bool TryGet(string? path, out string sortBy, out bool ascending)
    {
        sortBy = "Name";
        ascending = true;
        var key = NormalizeKey(path);
        if (key == null || !_entries.TryGetValue(key, out var e)) return false;
        sortBy = e.SortBy;
        ascending = e.Ascending;
        return true;
    }

    /// <summary>폴더의 정렬을 기록한다. 저장할 수 없는 경로·알 수 없는 기준이면 false.</summary>
    public bool Set(string? path, string sortBy, bool ascending)
    {
        var key = NormalizeKey(path);
        if (key == null || !KnownSortFields.Contains(sortBy)) return false;

        lock (_gate)
        {
            if (_disposed) return false;
            _entries[key] = new Entry(sortBy, ascending, ++_stamp);
            TrimToCapacity();
            MarkDirty();
        }
        return true;
    }

    public void Remove(string? path)
    {
        var key = NormalizeKey(path);
        if (key == null) return;
        lock (_gate)
        {
            if (_entries.TryRemove(key, out _)) MarkDirty();
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_entries.IsEmpty) return;
            _entries.Clear();
            MarkDirty();
        }
    }

    private void TrimToCapacity()
    {
        int excess = _entries.Count - _capacity;
        if (excess <= 0) return;
        foreach (var kv in _entries.OrderBy(kv => kv.Value.Stamp).Take(excess).ToList())
            _entries.TryRemove(kv.Key, out _);
    }

    private void MarkDirty()
    {
        _dirty = true;
        if (_saveDelayMs <= 0) { FlushLocked(); return; }
        _saveTimer.Change(_saveDelayMs, Timeout.Infinite);
    }

    /// <summary>파일에서 읽는다. 없거나 깨져 있으면 빈 상태로 시작한다 (예외를 밖으로 던지지 않는다).</summary>
    public void Load()
    {
        lock (_gate)
        {
            _entries.Clear();
            _stamp = 0;
            try
            {
                if (!File.Exists(_filePath)) return;
                using var doc = JsonDocument.Parse(File.ReadAllText(_filePath));
                if (!doc.RootElement.TryGetProperty("entries", out var arr) || arr.ValueKind != JsonValueKind.Array)
                    return;

                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var key = NormalizeKey(el.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null);
                    var sortBy = el.TryGetProperty("sortBy", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    if (key == null || sortBy == null || !KnownSortFields.Contains(sortBy)) continue;
                    bool asc = !el.TryGetProperty("ascending", out var a) || a.ValueKind != JsonValueKind.False;
                    long stamp = el.TryGetProperty("stamp", out var t) && t.TryGetInt64(out var tv) ? tv : 0;
                    _entries[key] = new Entry(sortBy, asc, stamp);
                    if (stamp > _stamp) _stamp = stamp;
                }
                TrimToCapacity();
            }
            catch (Exception ex)
            {
                _entries.Clear();
                Helpers.DebugLogger.Log($"[FolderSortStore] 읽기 실패 — 빈 상태로 시작: {ex.Message}");
            }
        }
    }

    /// <summary>바뀐 내용이 있으면 바로 파일에 쓴다. 앱 종료 시에도 호출한다.</summary>
    public void Flush()
    {
        lock (_gate) FlushLocked();
    }

    private void FlushLocked()
    {
        if (!_dirty) return;
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var payload = new
            {
                version = FileVersion,
                entries = _entries.OrderBy(kv => kv.Value.Stamp)
                    .Select(kv => new { path = kv.Key, sortBy = kv.Value.SortBy, ascending = kv.Value.Ascending, stamp = kv.Value.Stamp })
                    .ToList()
            };

            // 임시 파일에 쓴 뒤 바꿔치기 — 쓰는 도중 종료돼도 기존 파일은 온전하다.
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload));
            File.Move(tmp, _filePath, overwrite: true);
            _dirty = false;
        }
        catch (Exception ex)
        {
            Helpers.DebugLogger.Log($"[FolderSortStore] 저장 실패: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            FlushLocked();
            _disposed = true;
        }
        _saveTimer.Dispose();
    }
}
