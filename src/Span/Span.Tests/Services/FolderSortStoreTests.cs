using Span.Services;

namespace Span.Tests.Services;

/// <summary>Issue #83: 폴더별 정렬 저장소.</summary>
[TestClass]
public class FolderSortStoreTests
{
    private string _dir = "";
    private string FilePath => Path.Combine(_dir, "folder-sort.json");

    [TestInitialize]
    public void Init()
    {
        _dir = Path.Combine(Path.GetTempPath(), "SpanFolderSortTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private FolderSortStore NewStore(int capacity = FolderSortStore.DefaultCapacity)
        => new(FilePath, capacity, saveDelayMs: 0);

    // ── NormalizeKey ──

    [TestMethod]
    [DataRow(@"C:\Users\me\Downloads\", @"C:\Users\me\Downloads")]
    [DataRow(@"c:\Users\me\Downloads", @"C:\Users\me\Downloads")]
    [DataRow(@"C:/Users/me", @"C:\Users\me")]
    [DataRow(@"C:\", @"C:\")]
    [DataRow(@"d:\", @"D:\")]
    [DataRow(@"\\server\share\dir\", @"\\server\share\dir")]
    public void NormalizeKey_LocalAndUnc_Normalized(string input, string expected)
        => Assert.AreEqual(expected, FolderSortStore.NormalizeKey(input));

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow(@"relative\path")]
    [DataRow(@"archive://C:\a.zip/inner")]
    [DataRow("sftp://host/home")]
    [DataRow("ftp://host/pub")]
    [DataRow(@"\\?\C:\long")]
    [DataRow(@"\\")]
    [DataRow("C:")]
    public void NormalizeKey_NotRememberable_ReturnsNull(string? input)
        => Assert.IsNull(FolderSortStore.NormalizeKey(input));

    // ── Set / TryGet ──

    [TestMethod]
    public void TryGet_Missing_ReturnsFalse()
    {
        using var store = NewStore();
        Assert.IsFalse(store.TryGet(@"C:\a", out _, out _));
    }

    [TestMethod]
    public void Set_ThenTryGet_CaseAndSlashInsensitive()
    {
        using var store = NewStore();
        Assert.IsTrue(store.Set(@"C:\Projects\", "Name", true));
        Assert.IsTrue(store.TryGet(@"c:\projects", out var by, out var asc));
        Assert.AreEqual("Name", by);
        Assert.IsTrue(asc);
    }

    [TestMethod]
    public void Set_ExplicitName_IsStoredNotTreatedAsUnset()
    {
        using var store = NewStore();
        store.Set(@"C:\Projects", "DateModified", false);
        store.Set(@"C:\Projects", "Name", true);
        Assert.IsTrue(store.TryGet(@"C:\Projects", out var by, out var asc));
        Assert.AreEqual("Name", by);
        Assert.IsTrue(asc);
        Assert.AreEqual(1, store.Count);
    }

    [TestMethod]
    public void Set_UnknownField_Rejected()
    {
        using var store = NewStore();
        Assert.IsFalse(store.Set(@"C:\a", "Bogus", true));
        Assert.AreEqual(0, store.Count);
    }

    [TestMethod]
    public void Set_UnrememberablePath_Rejected()
    {
        using var store = NewStore();
        Assert.IsFalse(store.Set("sftp://host/x", "Name", true));
        Assert.IsFalse(store.Set(@"archive://C:\a.zip/x", "Name", true));
        Assert.AreEqual(0, store.Count);
    }

    [TestMethod]
    public void Set_DetailsOnlyFields_Accepted()
    {
        using var store = NewStore();
        Assert.IsTrue(store.Set(@"C:\a", "Location", true));
        Assert.IsTrue(store.Set(@"C:\b", "Git", false));
    }

    // ── 최대 개수 ──

    [TestMethod]
    public void Set_OverCapacity_EvictsLeastRecentlySet()
    {
        using var store = NewStore(capacity: 3);
        store.Set(@"C:\1", "Name", true);
        store.Set(@"C:\2", "Name", true);
        store.Set(@"C:\3", "Name", true);
        store.Set(@"C:\1", "Size", true); // 1을 다시 쓰면 가장 최근이 된다
        store.Set(@"C:\4", "Name", true);

        Assert.AreEqual(3, store.Count);
        Assert.IsFalse(store.TryGet(@"C:\2", out _, out _));
        Assert.IsTrue(store.TryGet(@"C:\1", out var by, out _));
        Assert.AreEqual("Size", by);
    }

    // ── 저장 / 읽기 ──

    [TestMethod]
    public void Flush_ThenLoad_RoundTrips()
    {
        using (var store = NewStore())
        {
            store.Set(@"C:\Users\me\Downloads", "Name", true);
            store.Set(@"D:\Shots", "DateModified", false);
            store.Flush();
        }

        using var reloaded = NewStore();
        reloaded.Load();
        Assert.AreEqual(2, reloaded.Count);
        Assert.IsTrue(reloaded.TryGet(@"D:\Shots", out var by, out var asc));
        Assert.AreEqual("DateModified", by);
        Assert.IsFalse(asc);
    }

    [TestMethod]
    public void Load_KeepsRecencyOrder_ForEviction()
    {
        using (var store = NewStore())
        {
            store.Set(@"C:\old", "Name", true);
            store.Set(@"C:\new", "Name", true);
        }

        using var reloaded = new FolderSortStore(FilePath, capacity: 2, saveDelayMs: 0);
        reloaded.Load();
        reloaded.Set(@"C:\newest", "Name", true);
        Assert.IsFalse(reloaded.TryGet(@"C:\old", out _, out _));
        Assert.IsTrue(reloaded.TryGet(@"C:\new", out _, out _));
    }

    [TestMethod]
    public void Load_MissingFile_StartsEmpty()
    {
        using var store = NewStore();
        store.Load();
        Assert.AreEqual(0, store.Count);
    }

    [TestMethod]
    [DataRow("{ this is not json")]
    [DataRow("")]
    [DataRow("[]")]
    [DataRow("{\"entries\": 5}")]
    public void Load_CorruptFile_StartsEmptyWithoutThrowing(string content)
    {
        File.WriteAllText(FilePath, content);
        using var store = NewStore();
        store.Load();
        Assert.AreEqual(0, store.Count);
    }

    [TestMethod]
    public void Load_SkipsInvalidEntries_KeepsValidOnes()
    {
        File.WriteAllText(FilePath,
            "{\"version\":1,\"entries\":[" +
            "{\"path\":\"C:\\\\ok\",\"sortBy\":\"Size\",\"ascending\":false,\"stamp\":1}," +
            "{\"path\":\"sftp://x/y\",\"sortBy\":\"Name\"}," +
            "{\"path\":\"C:\\\\bad\",\"sortBy\":\"Bogus\"}," +
            "{\"sortBy\":\"Name\"}," +
            "42]}");
        using var store = NewStore();
        store.Load();
        Assert.AreEqual(1, store.Count);
        Assert.IsTrue(store.TryGet(@"C:\ok", out var by, out var asc));
        Assert.AreEqual("Size", by);
        Assert.IsFalse(asc);
    }

    [TestMethod]
    public void Flush_LeavesNoTempFile()
    {
        using var store = NewStore();
        store.Set(@"C:\a", "Name", true);
        store.Flush();
        Assert.IsTrue(File.Exists(FilePath));
        Assert.IsFalse(File.Exists(FilePath + ".tmp"));
    }

    [TestMethod]
    public void Clear_RemovesAll_AndPersists()
    {
        using (var store = NewStore())
        {
            store.Set(@"C:\a", "Name", true);
            store.Clear();
        }
        using var reloaded = NewStore();
        reloaded.Load();
        Assert.AreEqual(0, reloaded.Count);
    }

    [TestMethod]
    public void Debounced_Dispose_FlushesPendingChanges()
    {
        using (var store = new FolderSortStore(FilePath, saveDelayMs: 60_000))
        {
            store.Set(@"C:\a", "Type", true);
            Assert.IsFalse(File.Exists(FilePath)); // 아직 디바운스 대기 중
        }
        using var reloaded = NewStore();
        reloaded.Load();
        Assert.IsTrue(reloaded.TryGet(@"C:\a", out var by, out _));
        Assert.AreEqual("Type", by);
    }

    // ── 동시 접근 ──

    [TestMethod]
    public void ConcurrentReadsDuringWrites_DoNotThrow()
    {
        using var store = new FolderSortStore(FilePath, capacity: 50, saveDelayMs: 5);
        using var cts = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 4).Select(n => Task.Run(() =>
        {
            int i = 0;
            while (!cts.IsCancellationRequested)
                store.TryGet($@"C:\f{i++ % 200}", out _, out _);
        })).ToArray();

        for (int i = 0; i < 2000; i++)
            store.Set($@"C:\f{i % 200}", i % 2 == 0 ? "Name" : "Size", i % 3 == 0);

        cts.Cancel();
        Task.WaitAll(readers);
        Assert.IsTrue(store.Count <= 50);
    }
}
