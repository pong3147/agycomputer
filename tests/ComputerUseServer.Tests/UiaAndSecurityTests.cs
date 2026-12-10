using System.Collections.ObjectModel;
using Xunit;

namespace ComputerUseServer.Tests;

public class UiaAndSecurityTests
{
    // --- LaunchApp Security Validation ---

    [Theory]
    [InlineData(@"C:\Temp\evil.bat")]
    [InlineData("script.bat")]
    [InlineData(@"C:\Temp\payload.ps1")]
    [InlineData("run.ps1")]
    [InlineData(@"C:\Temp\macro.vbs")]
    [InlineData("app.hta")]
    [InlineData(@"C:\Users\Public\shortcut.lnk")]
    [InlineData("cmd.exe")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData("powershell.exe")]
    [InlineData(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe")]
    [InlineData("pwsh.exe")]
    [InlineData("wscript.exe")]
    [InlineData("mshta.exe")]
    [InlineData("rundll32.exe")]
    [InlineData(@"\\evil\share\payload.exe")]
    [InlineData("//evil/share/payload.exe")]
    [InlineData(@"\??\C:\Windows\notepad.exe")]
    [InlineData(@"C:\Windows\notepad.exe:hiddenstream")]
    public async Task LaunchAppRejectsScriptsInterpretersShortcutsUncAndAds(string unsafeApp)
    {
        var wm = new WindowManager();
        await Assert.ThrowsAsync<InvalidOperationException>(() => wm.LaunchAppAsync(unsafeApp, waitMs: 200));
    }

    [Theory]
    [InlineData(@"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App /select,C:\Windows")]
    [InlineData("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App\" /root,C:\\Windows")]
    [InlineData("notepad & cmd.exe")]
    [InlineData("foo | calc.exe")]
    [InlineData("unregistered_fake_app_id_xyz")]
    public async Task LaunchAppRejectsExplorerArgInjectionAndUnregisteredAppIds(string injectionAttempt)
    {
        var wm = new WindowManager();
        await Assert.ThrowsAsync<InvalidOperationException>(() => wm.LaunchAppAsync(injectionAttempt, waitMs: 200));
    }

    [Fact]
    public async Task LaunchAppRejectsControlCharactersInAppIdAndArguments()
    {
        var wm = new WindowManager();
        await Assert.ThrowsAsync<ArgumentException>(() => wm.LaunchAppAsync("notepad.exe\ncmd.exe", waitMs: 200));
        await Assert.ThrowsAsync<ArgumentException>(() => wm.LaunchAppAsync("notepad.exe\0evil", waitMs: 200));

        var argList = new Collection<string>();
        Assert.Throws<ArgumentException>(() => WindowManager.ParseArgumentsIntoList("safe\ncmd.exe", argList));
        Assert.Throws<ArgumentException>(() => WindowManager.ParseArgumentsIntoList("safe\0arg", argList));

        WindowManager.ParseArgumentsIntoList("--file \"C:\\My Docs\\a.txt\" --flag", argList);
        Assert.Equal(new[] { "--file", @"C:\My Docs\a.txt", "--flag" }, argList);
    }

    [Theory]
    [InlineData("cmd", true)]
    [InlineData("cmd.exe", true)]
    [InlineData(@"C:\Windows\System32\cmd.exe", true)]
    [InlineData("powershell", true)]
    [InlineData("powershell.exe", true)]
    [InlineData("pwsh.exe", true)]
    [InlineData("mshta.exe", true)]
    [InlineData("wscript.exe", true)]
    [InlineData("notepad.exe", false)]
    [InlineData(@"C:\Program Files\App\myapp.exe", false)]
    public void IsBlockedInterpreterExeClassifiesShellsAccurately(string exe, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, WindowManager.IsBlockedInterpreterExe(exe));
    }

    [Theory]
    [InlineData(@"C:\Temp\a.bat")]
    [InlineData(@"C:\Temp\a.ps1")]
    [InlineData(@"C:\Temp\a.vbs")]
    [InlineData(@"C:\Temp\a.hta")]
    [InlineData(@"C:\Temp\a.lnk")]
    [InlineData("cmd.exe")]
    [InlineData("powershell.exe")]
    [InlineData(@"\\evil\share\app.exe")]
    [InlineData(@"C:\Windows\notepad.exe:ads")]
    public void ResolveLocalExePathRejectsDangerousTargets(string target)
    {
        Assert.Throws<InvalidOperationException>(() => WindowManager.ResolveLocalExePath(target));
    }

    // --- UiaEngine Rect & Password Redaction Safety ---

    [Fact]
    public void ConvertUiaRectRejectsNaNInfinityEmptyAndOverflowWithoutThrowing()
    {
        // Null / short arrays
        Assert.Equal(default, UiaEngine.ConvertUiaRect(null));
        Assert.Equal(default, UiaEngine.ConvertUiaRect(new double[] { 10, 20, 30 }));

        // NaN & Infinity & Rect.Empty ([+Inf, +Inf, -Inf, -Inf])
        Assert.Equal(default, UiaEngine.ConvertUiaRect(new[] { double.NaN, 0, 100, 100 }));
        Assert.Equal(default, UiaEngine.ConvertUiaRect(new[] { 0, double.NaN, 100, 100 }));
        Assert.Equal(default, UiaEngine.ConvertUiaRect(new[] { 0, 0, double.PositiveInfinity, 100 }));
        Assert.Equal(default, UiaEngine.ConvertUiaRect(new[] { double.NegativeInfinity, 0, 100, 100 }));
        Assert.Equal(default, UiaEngine.ConvertUiaRect(new[] { double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity }));

        // Negative width/height & out-of-range coordinates that would overflow int32
        Assert.Equal(default, UiaEngine.ConvertUiaRect(new[] { 10.0, 20.0, -5.0, 50.0 }));
        Assert.Equal(default, UiaEngine.ConvertUiaRect(new[] { 1e12, 0.0, 100.0, 100.0 }));
        Assert.Equal(default, UiaEngine.ConvertUiaRect(new[] { -2_000_000.0, 0.0, 100.0, 100.0 }));

        // Valid positive and negative multi-monitor coordinates convert cleanly
        var normal = UiaEngine.ConvertUiaRect(new[] { 100.4, 200.6, 300.2, 50.4 });
        Assert.Equal(100, normal.Left);
        Assert.Equal(201, normal.Top);
        Assert.Equal(401, normal.Right);
        Assert.Equal(251, normal.Bottom);

        var leftMonitor = UiaEngine.ConvertUiaRect(new[] { -1920.0, -100.0, 800.0, 600.0 });
        Assert.Equal(-1920, leftMonitor.Left);
        Assert.Equal(-100, leftMonitor.Top);
        Assert.Equal(-1120, leftMonitor.Right);
        Assert.Equal(500, leftMonitor.Bottom);
    }

    [Fact]
    public void FormatElementLineOutputsPasswordFlagAndNeverLeaksPasswordValue()
    {
        const string secret = "TopSecret_P@ssw0rd_98765!";
        var pwElement = new CachedElement
        {
            Index = 7,
            ControlTypeId = 50004,
            ControlType = "Edit",
            Name = "Password",
            IsEnabled = true,
            IsPassword = true,
            HasFocus = true,
            RelX = 50,
            RelY = 120,
            RelWidth = 220,
            RelHeight = 30,
            Actions = new List<string> { "SetValue" }
        };

        string line = UiaEngine.FormatElementLine(pwElement, secret, isSelected: false, toggleState: -1, expandState: -1);
        Assert.Contains("password", line);
        Assert.DoesNotContain(secret, line);
        Assert.DoesNotContain("val=", line);

        // Unfocused password element should render exact "[password]" flag
        pwElement.HasFocus = false;
        string unfocusedLine = UiaEngine.FormatElementLine(pwElement, secret, isSelected: false, toggleState: -1, expandState: -1);
        Assert.Contains("[password]", unfocusedLine);
        Assert.DoesNotContain(secret, unfocusedLine);

        // Non-password editable field displays its value normally without [password]
        var normalEdit = new CachedElement
        {
            Index = 8,
            ControlTypeId = 50004,
            ControlType = "Edit",
            Name = "Username",
            IsEnabled = true,
            IsPassword = false,
            RelX = 50,
            RelY = 80,
            RelWidth = 220,
            RelHeight = 30
        };
        string normalLine = UiaEngine.FormatElementLine(normalEdit, "alice@example.com", isSelected: false, toggleState: -1, expandState: -1);
        Assert.Contains("val=\"alice@example.com\"", normalLine);
        Assert.DoesNotContain("password", normalLine);
    }

    [Fact]
    public void FormatElementLineOmitsBoundsByDefaultAndIncludesWhenRequested()
    {
        var btn = new CachedElement
        {
            Index = 5,
            ControlTypeId = 50000,
            ControlType = "Button",
            Name = "Save",
            IsEnabled = true,
            RelX = 50,
            RelY = 120,
            RelWidth = 220,
            RelHeight = 30,
            Actions = new List<string> { "Invoke" }
        };

        string compactLine = UiaEngine.FormatElementLine(btn, "", isSelected: false, toggleState: -1, expandState: -1);
        Assert.DoesNotContain("(50,120,220x30)", compactLine);
        Assert.Contains("[5] Button \"Save\"", compactLine);

        string withBoundsLine = UiaEngine.FormatElementLine(btn, "", isSelected: false, toggleState: -1, expandState: -1, includeBounds: true);
        Assert.Contains("(50,120,220x30)", withBoundsLine);
    }

    [Fact]
    public void UiaEngineValidatesStaleTtlNullElementAndEditableControlRules()
    {
        using var uia = new UiaEngine();

        // Expired TTL throws Stale element_index
        var expired = new CachedElement
        {
            Index = 3,
            ControlType = "Button",
            Name = "Submit",
            CapturedAtUtc = DateTime.UtcNow.AddSeconds(-(UiaEngine.DefaultObservationTtlSeconds + 10)),
            Element = null
        };
        var exExpired = Assert.Throws<InvalidOperationException>(() => uia.ValidateLiveElement(expired));
        Assert.Contains("Stale element_index", exExpired.Message, StringComparison.OrdinalIgnoreCase);

        // Fresh timestamp but null COM element throws Stale element_index
        var detached = new CachedElement
        {
            Index = 4,
            ControlType = "Button",
            Name = "Cancel",
            CapturedAtUtc = DateTime.UtcNow,
            Element = null
        };
        var exDetached = Assert.Throws<InvalidOperationException>(() => uia.ValidateLiveElement(detached));
        Assert.Contains("Stale element_index", exDetached.Message, StringComparison.OrdinalIgnoreCase);

        // IsEditableControl rules
        Assert.True(uia.IsEditableControl(new CachedElement { ControlTypeId = 50004, IsReadOnly = false }));
        Assert.True(uia.IsEditableControl(new CachedElement { ControlTypeId = 50030, IsReadOnly = false }));
        Assert.True(uia.IsEditableControl(new CachedElement { ControlTypeId = 50025, Actions = new List<string> { "SetValue" } }));
        Assert.False(uia.IsEditableControl(new CachedElement { ControlTypeId = 50004, IsReadOnly = true }));
        Assert.False(uia.IsEditableControl(new CachedElement { ControlTypeId = 50000, IsReadOnly = false }));

        // RuntimeIdsEqual checks
        Assert.True(UiaEngine.RuntimeIdsEqual(new[] { 42, 1001, 3 }, new[] { 42, 1001, 3 }));
        Assert.False(UiaEngine.RuntimeIdsEqual(new[] { 42, 1001, 3 }, new[] { 42, 1001, 4 }));
        Assert.False(UiaEngine.RuntimeIdsEqual(new[] { 42, 1001 }, new[] { 42, 1001, 3 }));
        Assert.False(UiaEngine.RuntimeIdsEqual(null, new[] { 1 }));
    }

    [Theory]
    [InlineData("python.exe", true)]
    [InlineData("pythonw.exe", true)]
    [InlineData("py.exe", true)]
    [InlineData("node.exe", true)]
    [InlineData("dotnet.exe", true)]
    [InlineData("wt.exe", true)]
    [InlineData("explorer.exe", true)]
    [InlineData("ssh.exe", true)]
    [InlineData("curl.exe", true)]
    [InlineData("git.exe", true)]
    [InlineData("winget.exe", true)]
    [InlineData("taskkill.exe", true)]
    [InlineData("calc.exe", false)]
    public void ExpandedBlockedInterpreterExesRejectsLolbinsAndTerminals(string exe, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, WindowManager.IsBlockedInterpreterExe(exe));
    }

    [Theory]
    [InlineData("Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", "Windows Terminal", true)]
    [InlineData(@"C:\Program Files\Git\git-bash.exe", "Git Bash", true)]
    [InlineData("CanonicalGroupLimited.Ubuntu_79rhkp1fndgsc!ubuntu", "Ubuntu", true)]
    [InlineData("PythonSoftwareFoundation.Python.3.12_qbz5n2kfra8p0!Python", "Python 3.12", true)]
    [InlineData("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "Calculator", false)]
    public void IsBlockedAppsFolderEntryBlocksTerminalsAndInterpreters(string appId, string displayName, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, WindowManager.IsBlockedAppsFolderEntry(appId, displayName));
    }

    [Fact]
    public async Task LaunchAppRejectsUnregisteredFakeUwpAumid()
    {
        var wm = new WindowManager();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            wm.LaunchAppAsync("FakeUnregisteredPkg_1234567890abc!App", waitMs: 200));
        Assert.Contains("not registered", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseArgumentsIntoListFollowsMsvcrtBackslashQuoteRules()
    {
        var args1 = new Collection<string>();
        WindowManager.ParseArgumentsIntoList("--dir \"C:\\My Docs\\\\\" --flag", args1);
        Assert.Equal(new[] { "--dir", @"C:\My Docs\", "--flag" }, args1);

        var args2 = new Collection<string>();
        WindowManager.ParseArgumentsIntoList("a\\\"b c\\\\\\\"d", args2);
        Assert.Equal(new[] { "a\"b", "c\\\"d" }, args2);
    }

    [Fact]
    public void TryReadNvdaIniSharedReadsWhileOpenedForWrite()
    {
        string tmpIni = Path.Combine(Path.GetTempPath(), $"agy_nvda_shared_{Guid.NewGuid():N}.ini");
        try
        {
            using (var writer = new FileStream(tmpIni, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes("[vision]\n[[screenCurtain]]\nenabled = True\n");
                writer.Write(bytes, 0, bytes.Length);
                writer.Flush();

                Assert.True(WindowManager.TryReadNvdaIniShared(tmpIni, out string content));
                Assert.True(WindowManager.ParseNvdaScreenCurtainEnabled(content));
            }
        }
        finally
        {
            try { if (File.Exists(tmpIni)) File.Delete(tmpIni); } catch { }
        }
    }
}
