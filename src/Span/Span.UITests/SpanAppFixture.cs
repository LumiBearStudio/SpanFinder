using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;
using System.Diagnostics;
using System.IO;

namespace Span.UITests;

/// <summary>
/// Shared fixture that manages FlaUI automation handle to the SPAN Finder application.
///
/// WinUI 3 apps require MSIX packaging and cannot be launched via Application.Launch(),
/// so the fixture activates the packaged app through the shell and attaches to it.
/// It also relaunches the app if a test closes the last tab (which exits SPAN).
///
/// Usage:
///   dotnet test src/Span/Span.UITests/Span.UITests.csproj -p:Platform=x64
///   (the dev MSIX must be registered — see tools/test/README.md)
/// </summary>
public static class SpanAppFixture
{
    private static Application? _app;
    private static UIA3Automation? _automation;
    private static Window? _cachedWindow;

    /// <summary>
    /// Package AUMID. Running Span.exe directly shows no window because packaged
    /// identity is required, so activation has to go through the shell.
    /// </summary>
    private const string Aumid = "LumiBearStudio.SPANFinder_zv1cz7a6mb9x2!App";

    /// <summary>
    /// Universal paths guaranteed to exist on any Windows machine.
    /// Use these instead of hardcoded E:\TEST paths.
    /// </summary>
    public static readonly string NavPath = @"C:\Windows";
    public static readonly string NavPathSub = @"C:\Windows\System32";
    public static readonly string NavPathAlt = @"C:\Users\Public";

    /// <summary>
    /// Attach to the running SPAN Finder process and return its main window.
    /// Caches the window handle across calls within the same test session.
    /// </summary>
    public static Window GetMainWindow(int timeoutSeconds = 10)
    {
        if (_cachedWindow != null)
        {
            try
            {
                // Verify window is still valid
                _ = _cachedWindow.Title;
                return _cachedWindow;
            }
            catch
            {
                _cachedWindow = null;
            }
        }

        _automation ??= new UIA3Automation();

        if (_app == null || _app.HasExited)
        {
            var processes = Process.GetProcessesByName("Span");
            if (processes.Length == 0)
            {
                // A test may have closed the last tab, which exits the app. Relaunch
                // rather than throw: otherwise every remaining test in the run
                // cascade-fails on this one line (measured: 94 of 110 failures).
                if (!TryLaunchApp())
                {
                    throw new InvalidOperationException(
                        "SPAN Finder is not running and could not be launched.\n" +
                        $"Tried: explorer.exe shell:AppsFolder\\{Aumid}\n" +
                        "Check that the dev MSIX is registered (Add-AppxPackage -Register).");
                }

                processes = Process.GetProcessesByName("Span");
                if (processes.Length == 0)
                    throw new InvalidOperationException("SPAN Finder was launched but no process was found.");
            }

            _app = Application.Attach(processes[0]);
        }

        var mainWindow = _app.GetMainWindow(_automation, TimeSpan.FromSeconds(timeoutSeconds));
        if (mainWindow == null)
            throw new TimeoutException($"SPAN Finder main window did not appear within {timeoutSeconds}s");

        _cachedWindow = mainWindow;
        return mainWindow;
    }

    /// <summary>
    /// Detach from the application (does NOT close it).
    /// Tests should not close the app — the user controls the app lifecycle.
    /// </summary>
    public static void Detach()
    {
        _cachedWindow = null;
        // Do NOT call _app.Close() — we're just detaching, not closing
        _app?.Dispose();
        _automation?.Dispose();
        _app = null;
        _automation = null;
    }

    /// <summary>
    /// Bring the SPAN window to foreground and ensure it has keyboard focus.
    /// Call this before any keyboard input in tests.
    /// </summary>
    public static void Focus(Window window)
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                window.SetForeground();
                FlaUI.Core.Input.Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(200));
                return;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Thread.Sleep(500);
            }
        }
        // Last resort: just wait and hope the window is focused
        FlaUI.Core.Input.Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(500));
    }

    /// <summary>
    /// True when a SPAN Finder process is alive.
    /// </summary>
    public static bool IsAppAlive() => Process.GetProcessesByName("Span").Length > 0;

    /// <summary>
    /// Activate the packaged app through the shell and wait for its main window.
    /// Clears the cached FlaUI handles so the caller re-attaches to the new process.
    /// </summary>
    public static bool TryLaunchApp(int timeoutSeconds = 60)
    {
        _cachedWindow = null;
        _app = null;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{Aumid}")
            {
                UseShellExecute = true
            });
        }
        catch
        {
            return false;
        }

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < timeoutSeconds)
        {
            Thread.Sleep(500);
            var procs = Process.GetProcessesByName("Span");
            if (procs.Length > 0 && procs[0].MainWindowHandle != IntPtr.Zero)
            {
                Thread.Sleep(2000);   // let the first navigation settle
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Close the current tab, then verify the app survived.
    ///
    /// Ctrl+W on the LAST tab exits SPAN. The tab strip is an ItemsRepeater and does not
    /// appear in the UIA tree, so tests cannot count tabs and the close cannot be made
    /// conditional. Every caller opens something first and closes it afterwards, so the
    /// close is only dangerous when that open silently failed.
    ///
    /// Relaunches the app if the close killed it and returns false, keeping the damage
    /// inside the calling test instead of taking down the rest of the run.
    /// </summary>
    public static bool SafeCloseTab(Window window)
    {
        FlaUI.Core.Input.Keyboard.TypeSimultaneously(
            FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL,
            FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_W);
        FlaUI.Core.Input.Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(500));

        // The app force-kills itself once the last window closes, so give it a moment.
        Thread.Sleep(500);
        if (IsAppAlive()) return true;

        Console.WriteLine("[SpanAppFixture] Ctrl+W closed the last tab and exited SPAN - relaunching.");
        TryLaunchApp();
        return false;
    }

    /// <summary>
    /// Find element by AutomationId in the given parent.
    /// </summary>
    public static AutomationElement? FindById(AutomationElement parent, string automationId)
    {
        return parent.FindFirstDescendant(cf => cf.ByAutomationId(automationId));
    }

    /// <summary>
    /// Find element by AutomationId, throwing if not found.
    /// </summary>
    public static AutomationElement FindByIdOrThrow(AutomationElement parent, string automationId)
    {
        return parent.FindFirstDescendant(cf => cf.ByAutomationId(automationId))
            ?? throw new InvalidOperationException($"Element with AutomationId '{automationId}' not found");
    }

    /// <summary>
    /// Poll for an element by AutomationId until it appears or timeout.
    /// Useful for elements that become visible after UI transitions (e.g., Collapsed → Visible).
    /// </summary>
    public static AutomationElement? WaitForElement(AutomationElement parent, string automationId, int timeoutMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var el = FindById(parent, automationId);
            if (el != null) return el;
            Thread.Sleep(100);
        }
        return null;
    }

    /// <summary>
    /// Navigate to a path via the Ctrl+L address bar and confirm the app actually got there.
    /// Returns false when arrival could not be confirmed — callers must not write, delete or
    /// rename anything after a false, because the app is still showing the previous folder.
    /// </summary>
    public static bool NavigateToPath(Window window, string path, int addressBarTimeoutMs = 5000)
    {
        Focus(window);

        FlaUI.Core.Input.Keyboard.TypeSimultaneously(
            FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL,
            FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_L);

        var textBox = WaitForElement(window, "TextBox_AddressBar", addressBarTimeoutMs);
        if (textBox == null) return false;

        FlaUI.Core.Input.Keyboard.TypeSimultaneously(
            FlaUI.Core.WindowsAPI.VirtualKeyShort.CONTROL,
            FlaUI.Core.WindowsAPI.VirtualKeyShort.KEY_A);
        FlaUI.Core.Input.Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(100));
        FlaUI.Core.Input.Keyboard.Type(path);
        FlaUI.Core.Input.Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(200));
        FlaUI.Core.Input.Keyboard.Type(FlaUI.Core.WindowsAPI.VirtualKeyShort.RETURN);
        FlaUI.Core.Input.Wait.UntilInputIsProcessed(TimeSpan.FromMilliseconds(1000));

        return WaitUntilFolderShown(window, path);
    }

    /// <summary>
    /// Confirm the folder at <paramref name="path"/> is the one on screen.
    ///
    /// Typing a path and pressing Enter proves nothing. The previous implementation returned
    /// true right after the keystrokes, so tests went on to copy, delete and F2-rename
    /// whatever folder was still displayed — which was C:\Windows. The 2026-10-29 sweep
    /// caught an inline rename starting on C:\Windows\appcompat; only NTFS permissions
    /// stopped it from going through.
    ///
    /// Neither usable path readout exists in UIA: the breadcrumb is an ItemsRepeater (no peer)
    /// and the Ctrl+L box exposes no Value pattern. So arrival is confirmed by looking for an
    /// entry the folder is known to contain. This only works because
    /// FileSystemViewModel.ToString() returns DisplayName — before that fix every item was
    /// exposed to UIA as "Span.ViewModels.FileViewModel".
    /// </summary>
    public static bool WaitUntilFolderShown(Window window, string path, int timeoutMs = 6000)
    {
        string[] markers;
        try
        {
            var entries = new DirectoryInfo(path).EnumerateFileSystemInfos()
                .Where(e => (e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
                .ToArray();

            // Mirror the app's default order (folders first, then by name) so the markers are
            // near the top of the list and therefore realized rather than virtualized away.
            bool IsDir(FileSystemInfo e) => (e.Attributes & FileAttributes.Directory) != 0;
            markers = entries.Where(IsDir).Select(e => e.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Concat(entries.Where(e => !IsDir(e)).Select(e => e.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                .Take(5)
                .ToArray();
        }
        catch
        {
            // Folder is gone or unreadable from the test process — nothing to assert against.
            return false;
        }

        if (markers.Length == 0)
        {
            // Legitimately empty folder: there is no marker to look for.
            Thread.Sleep(800);
            return Directory.Exists(path);
        }

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            foreach (var marker in markers)
            {
                if (window.FindFirstDescendant(cf => cf.ByName(marker)) != null) return true;

                // "Show file extensions" off makes DisplayName drop the extension.
                var bare = Path.GetFileNameWithoutExtension(marker);
                if (!string.Equals(bare, marker, StringComparison.Ordinal) &&
                    window.FindFirstDescendant(cf => cf.ByName(bare)) != null) return true;
            }
            Thread.Sleep(200);
        }

        Console.WriteLine($"[SpanAppFixture] navigation to '{path}' NOT confirmed in {timeoutMs}ms " +
                          $"(looked for: {string.Join(", ", markers)}) - refusing to report success");
        return false;
    }

    /// <summary>
    /// Ensure app is in Explorer mode (not Home/Settings).
    /// Navigates to C:\ if currently in Home mode.
    /// </summary>
    public static void EnsureExplorerMode(Window window)
    {
        // WinUI 3 Grid containers (Host_Miller etc.) don't create UIA peers.
        // Check for explorer-specific buttons instead.
        var viewModeBtn = FindById(window, "Button_ViewMode");
        var backBtn = FindById(window, "Button_Back");
        if (viewModeBtn != null || backBtn != null) return;

        // Also try Grid hosts as fallback (they work in some cases)
        var miller = FindById(window, "Host_Miller");
        var details = FindById(window, "Host_Details");
        if (miller != null || details != null) return;

        // Navigate to fallback path to exit Home mode
        NavigateToPath(window, @"C:\");
    }

    /// <summary>
    /// Safely read the Name property of an automation element.
    /// Returns null if the property is not supported (avoids PropertyNotSupportedException).
    /// </summary>
    public static string? SafeGetName(AutomationElement element)
    {
        try
        {
            return element.Name;
        }
        catch (FlaUI.Core.Exceptions.PropertyNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Create a temporary test directory with sample files for writable tests.
    /// Returns the directory path. Caller is responsible for cleanup.
    /// </summary>
    public static string CreateTestDirectory(int fileCount = 5)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SpanTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        for (int i = 0; i < fileCount; i++)
        {
            File.WriteAllText(Path.Combine(tempDir, $"testfile_{i:D3}.txt"), $"Test content {i}");
        }
        return tempDir;
    }

    /// <summary>
    /// Clean up a test directory created by CreateTestDirectory.
    /// Navigates away first to prevent app crash from viewing a deleted directory.
    /// </summary>
    public static void CleanupTestDirectory(string? path)
    {
        if (path == null || !Directory.Exists(path)) return;

        // Navigate away from the test directory before deleting it
        try
        {
            var window = GetMainWindowOrNull();
            if (window != null)
            {
                NavigateToPath(window, NavPath);
            }
        }
        catch { /* app may have closed */ }

        // Small delay to let the app finish navigating
        Thread.Sleep(500);

        try { Directory.Delete(path, true); }
        catch { /* ignore cleanup failures */ }
    }

    /// <summary>
    /// Try to get the main window without throwing if the process is gone.
    /// </summary>
    private static Window? GetMainWindowOrNull()
    {
        try
        {
            if (_app == null || _automation == null) return null;
            var process = System.Diagnostics.Process.GetProcessesByName("Span");
            if (process.Length == 0) return null;
            return _app.GetMainWindow(_automation);
        }
        catch { return null; }
    }
}
