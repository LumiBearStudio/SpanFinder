using System;
using System.IO;

namespace Span.Services;

/// <summary>
/// Issue #83: 앱 전체에서 공유하는 폴더별 정렬 저장소(<see cref="FolderSortStore"/>)와 켜짐 여부.
/// 앱은 단일 프로세스(여러 창 공유)이므로 저장소도 하나다.
/// </summary>
public static class FolderSortPreferences
{
    public const string SettingKey = "RememberFolderSort";
    private const string FileName = "folder-sort.json";

    private static readonly Lazy<FolderSortStore> s_store = new(CreateStore, isThreadSafe: true);
    private static volatile int s_enabled = -1; // -1: 아직 안 읽음, 0: 끔, 1: 켬

    public static FolderSortStore Store => s_store.Value;

    /// <summary>폴더마다 정렬 기억 (설정 > 탐색, 기본 켬). 백그라운드 스레드에서도 읽는다.</summary>
    public static bool Enabled
    {
        get
        {
            int v = s_enabled;
            if (v < 0)
            {
                bool on = true;
                try
                {
                    var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
                    if (values.TryGetValue(SettingKey, out var obj) && obj is bool b) on = b;
                }
                catch (Exception ex) { Helpers.DebugLogger.Log($"[FolderSort] 설정 읽기 실패: {ex.Message}"); }
                s_enabled = v = on ? 1 : 0;
            }
            return v == 1;
        }
        set => s_enabled = value ? 1 : 0;
    }

    private static FolderSortStore CreateStore()
    {
        string path;
        try { path = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, FileName); }
        catch
        {
            // 비패키지 실행 등 ApplicationData가 없을 때
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpanFinder", FileName);
        }
        var store = new FolderSortStore(path);
        store.Load();
        Helpers.DebugLogger.Log($"[FolderSort] 저장소 로드: {store.Count}개 ({path})");
        return store;
    }

    /// <summary>아직 쓰지 않은 변경을 저장 (창 닫을 때). 저장소를 만든 적 없으면 아무것도 안 한다.</summary>
    public static void Flush()
    {
        if (s_store.IsValueCreated) s_store.Value.Flush();
    }
}
