using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer;

public sealed class WindowManager
{
    private readonly ConcurrentDictionary<string, string> _exeDisplayNameCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Lazy<bool> CurrentProcessElevatedLazy = new(ComputeCurrentProcessElevated);
    private static readonly Lazy<uint> CurrentProcessIntegrityLazy = new(ComputeCurrentProcessIntegrityRid);

    private static readonly HashSet<string> IgnoredShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "DV2ControlHost", "MsgrIMEWindowClass", "SysShadow", "Button",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameInputSinkWindow",
        "ForegroundStaging", "EdgeUiInputTopWndClass", "NativeHWNDHost"
    };

    // During click-through Z-order hit-testing, Shell_TrayWnd and Shell_SecondaryTrayWnd (taskbar)
    // CAN legitimately occlude target windows and must NOT be skipped.
    private static readonly HashSet<string> HitTestIgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "SysShadow",
        "ApplicationFrameInputSinkWindow", "ForegroundStaging",
        "EdgeUiInputTopWndClass", "MsgrIMEWindowClass"
    };

    private static readonly HashSet<string> SystemOverlayClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows.UI.Core.CoreWindow",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "XamlExplorerHostIslandWindow"
    };

    private static readonly HashSet<string> SystemOverlayProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe",
        "SearchHost.exe",
        "SearchApp.exe",
        "ScreenClippingHost.exe"
    };

    // Note: "Chrome_WidgetWin_1" is intentionally EXCLUDED here because Chrome/Edge/VS Code/Electron
    // use Chrome_WidgetWin_1 for main top-level browser windows. Genuine Chromium transient popups
    // are distinguished by window style/title in IsPopupWindowStyle().
    private static readonly HashSet<string> PopupClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "#32768", "ComboLBox", "DropDown", "Popup", "Net UI Tool Window",
        "Xaml_WindowedPopupClass", "Chrome_WidgetWin_2",
        "MozillaDropShadowWindowClass", "tooltips_class32"
    };

    private static readonly HashSet<string> BlockedScriptExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe",
        ".js", ".jse", ".wsf", ".wsh", ".hta", ".scr", ".pif",
        ".com", ".msi", ".msp", ".mst", ".reg", ".lnk", ".url",
        ".cpl", ".msc", ".inf", ".jar", ".py", ".pyw", ".rb", ".sh",
        ".dll", ".ocx"
    };

    private static readonly HashSet<string> BlockedInterpreterExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "pwsh.exe", "powershell_ise.exe",
        "wscript.exe", "cscript.exe", "mshta.exe",
        "rundll32.exe", "regsvr32.exe", "certutil.exe", "bitsadmin.exe",
        "msiexec.exe", "reg.exe", "regedit.exe", "schtasks.exe",
        "wmic.exe", "conhost.exe", "openconsole.exe", "wt.exe", "windowsterminal.exe",
        "explorer.exe", "wsl.exe", "bash.exe", "sh.exe", "mintty.exe", "git-bash.exe",
        "ubuntu.exe", "debian.exe", "kali.exe", "opensuse-leap.exe",
        "python.exe", "pythonw.exe", "py.exe", "node.exe", "dotnet.exe",
        "ssh.exe", "scp.exe", "sftp.exe", "curl.exe", "tar.exe",
        "sc.exe", "net.exe", "net1.exe", "netsh.exe", "taskkill.exe",
        "icacls.exe", "takeown.exe", "winget.exe", "git.exe",
        "hh.exe", "ftp.exe", "telnet.exe", "cmdl32.exe", "mavinject.exe",
        "syncappvpublishingserver.exe",
        "forfiles.exe", "pcalua.exe", "odbcconf.exe", "msdt.exe",
        "cmstp.exe", "installutil.exe", "msbuild.exe"
    };

    private static readonly Regex StrictUwpAumidRegex = new(
        @"^[A-Za-z0-9._-]+![A-Za-z0-9._-]+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public bool IsDesktopLocked()
    {
        IntPtr hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (hDesk == IntPtr.Zero)
            return true;
        CloseDesktop(hDesk);

        var fg = GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            GetWindowThreadProcessId(fg, out uint pid);
            var (exe, _, _) = GetProcessMetadata((int)pid);
            if (!string.IsNullOrEmpty(exe) &&
                Path.GetFileName(exe).Equals("LockApp.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsWindowCloaked(IntPtr hwnd)
    {
        int hr = DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, Marshal.SizeOf<int>());
        return hr == 0 && cloaked != 0;
    }

    internal static RECT GetVisibleBounds(IntPtr hwnd)
    {
        int hr = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT ext, Marshal.SizeOf<RECT>());
        if (hr == 0 && ext.Width > 0 && ext.Height > 0)
            return ext;
        GetWindowRect(hwnd, out RECT rect);
        return rect;
    }

    public static string GetWindowTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    public static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        int len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : "";
    }

    // --- UIPI Elevation & Integrity Detection ---

    private static bool ComputeCurrentProcessElevated()
    {
        IntPtr hToken = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out hToken) || hToken == IntPtr.Zero)
                return false;
            return IsTokenElevated(hToken);
        }
        finally
        {
            if (hToken != IntPtr.Zero) CloseHandle(hToken);
        }
    }

    private static uint ComputeCurrentProcessIntegrityRid()
    {
        IntPtr hToken = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out hToken) || hToken == IntPtr.Zero)
                return SECURITY_MANDATORY_MEDIUM_RID;
            uint rid = TryGetTokenIntegrityRid(hToken);
            return rid != 0 ? rid : SECURITY_MANDATORY_MEDIUM_RID;
        }
        finally
        {
            if (hToken != IntPtr.Zero) CloseHandle(hToken);
        }
    }

    private static bool IsTokenElevated(IntPtr hToken)
    {
        if (GetTokenInformation(hToken, TokenElevation, out TOKEN_ELEVATION elev, (uint)Marshal.SizeOf<TOKEN_ELEVATION>(), out _))
        {
            if (elev.TokenIsElevated != 0)
                return true;
        }
        uint integrityRid = TryGetTokenIntegrityRid(hToken);
        return integrityRid >= SECURITY_MANDATORY_HIGH_RID;
    }

    private static uint TryGetTokenIntegrityRid(IntPtr hToken)
    {
        GetTokenInformation(hToken, TokenIntegrityLevel, IntPtr.Zero, 0, out uint needed);
        if (needed == 0 || needed > 4096)
            return 0;

        IntPtr buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetTokenInformation(hToken, TokenIntegrityLevel, buf, needed, out _))
                return 0;

            var label = Marshal.PtrToStructure<TOKEN_MANDATORY_LABEL>(buf);
            if (label.Label.Sid == IntPtr.Zero)
                return 0;

            IntPtr countPtr = GetSidSubAuthorityCount(label.Label.Sid);
            if (countPtr == IntPtr.Zero)
                return 0;

            byte count = Marshal.ReadByte(countPtr);
            if (count == 0)
                return 0;

            IntPtr ridPtr = GetSidSubAuthority(label.Label.Sid, (uint)(count - 1));
            if (ridPtr == IntPtr.Zero)
                return 0;

            return (uint)Marshal.ReadInt32(ridPtr);
        }
        catch
        {
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public static bool IsCurrentProcessElevated() => CurrentProcessElevatedLazy.Value;

    public static bool IsProcessElevated(int pid)
    {
        if (pid <= 0) return false;
        if (pid == Environment.ProcessId) return IsCurrentProcessElevated();

        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (hProc == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            // Access denied on PROCESS_QUERY_LIMITED_INFORMATION indicates a protected/SYSTEM/elevated process.
            return err == ERROR_ACCESS_DENIED;
        }

        IntPtr hToken = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out hToken) || hToken == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return err == ERROR_ACCESS_DENIED;
            }
            return IsTokenElevated(hToken);
        }
        finally
        {
            if (hToken != IntPtr.Zero) CloseHandle(hToken);
            CloseHandle(hProc);
        }
    }

    public static uint GetProcessIntegrityLevel(int pid)
    {
        if (pid <= 0) return 0;
        if (pid == Environment.ProcessId) return CurrentProcessIntegrityLazy.Value;

        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (hProc == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            return err == ERROR_ACCESS_DENIED ? SECURITY_MANDATORY_SYSTEM_RID : 0;
        }

        IntPtr hToken = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out hToken) || hToken == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                return err == ERROR_ACCESS_DENIED ? SECURITY_MANDATORY_HIGH_RID : 0;
            }
            return TryGetTokenIntegrityRid(hToken);
        }
        finally
        {
            if (hToken != IntPtr.Zero) CloseHandle(hToken);
            CloseHandle(hProc);
        }
    }

    public static bool IsTargetHigherPrivilege(int targetPid)
    {
        if (targetPid <= 0 || targetPid == Environment.ProcessId)
            return false;

        if (!IsCurrentProcessElevated() && IsProcessElevated(targetPid))
            return true;

        uint targetRid = GetProcessIntegrityLevel(targetPid);
        return targetRid != 0 && targetRid > CurrentProcessIntegrityLazy.Value;
    }

    // --- UWP / Process Metadata ---

    public int GetEffectiveWindowPid(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return 0;
        GetWindowThreadProcessId(hwnd, out uint rawPid);
        if (rawPid == 0) return 0;

        var (exePath, _, _) = GetProcessMetadata((int)rawPid);
        if (!string.IsNullOrEmpty(exePath) &&
            Path.GetFileName(exePath).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            uint coreWindowPid = 0;
            uint fallbackChildPid = 0;
            EnumChildWindows(hwnd, (child, _) =>
            {
                GetWindowThreadProcessId(child, out uint cPid);
                if (cPid != 0 && cPid != rawPid)
                {
                    string childCls = GetWindowClassName(child);
                    if (childCls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
                    {
                        coreWindowPid = cPid;
                        return false;
                    }
                    if (fallbackChildPid == 0)
                        fallbackChildPid = cPid;
                }
                return true;
            }, IntPtr.Zero);

            if (coreWindowPid != 0) return (int)coreWindowPid;
            if (fallbackChildPid != 0) return (int)fallbackChildPid;
        }

        return (int)rawPid;
    }

    public (string ExePath, string Aumid, string DisplayName) GetProcessMetadata(int pid)
    {
        if (pid <= 0) return ("", "", "");
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (hProc == IntPtr.Zero)
            return ("", "", "");
        try
        {
            string exePath = "";
            uint cap = 1024;
            var sb = new StringBuilder((int)cap);
            if (QueryFullProcessImageNameW(hProc, 0, sb, ref cap))
                exePath = sb.ToString();

            string aumid = "";
            uint aumidLen = 256;
            var aumidSb = new StringBuilder((int)aumidLen);
            if (GetApplicationUserModelId(hProc, ref aumidLen, aumidSb) == 0)
                aumid = aumidSb.ToString();

            string displayName = "";
            if (!string.IsNullOrEmpty(exePath))
            {
                displayName = _exeDisplayNameCache.GetOrAdd(exePath, path =>
                {
                    try
                    {
                        var vi = FileVersionInfo.GetVersionInfo(path);
                        if (!string.IsNullOrWhiteSpace(vi.ProductName))
                            return vi.ProductName.Trim();
                        if (!string.IsNullOrWhiteSpace(vi.FileDescription))
                            return vi.FileDescription.Trim();
                    }
                    catch { }
                    return Path.GetFileNameWithoutExtension(path);
                });
            }
            return (exePath, aumid, displayName);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static bool IsSystemOverlayWindow(string className, string exePath)
    {
        if (SystemOverlayClasses.Contains(className))
            return true;
        if (!string.IsNullOrEmpty(exePath))
        {
            string exeName = Path.GetFileName(exePath);
            if (SystemOverlayProcesses.Contains(exeName))
                return true;
        }
        return false;
    }

    internal static bool IsPopupWindowStyle(string className, long style, long exStyle, string title)
    {
        if (PopupClasses.Contains(className))
            return true;

        if (className.Equals("Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase))
        {
            // Main Chrome/Edge/VS Code/Electron top-level windows carry caption/thickframe/appwindow
            // or a non-empty title; transient dropdowns/menus do not.
            bool hasAppFrame = (style & WS_CAPTION) != 0 ||
                               (style & WS_THICKFRAME) != 0 ||
                               (exStyle & WS_EX_APPWINDOW) != 0;
            if (hasAppFrame)
                return false;

            bool isPopupStyle = (style & WS_POPUP) != 0 ||
                                (exStyle & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) != 0;
            return isPopupStyle && string.IsNullOrWhiteSpace(title);
        }

        return false;
    }

    private static bool IsTransientPopupWindow(IntPtr hwnd, string className)
    {
        if (PopupClasses.Contains(className))
            return true;
        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        string title = GetWindowTitle(hwnd);
        return IsPopupWindowStyle(className, style, exStyle, title);
    }

    public bool IsTransientPopupWindow(long windowId)
    {
        if (windowId == 0) return false;
        IntPtr hwnd = new(windowId);
        if (!IsWindow(hwnd)) return false;
        string cls = GetWindowClassName(hwnd);
        return IsTransientPopupWindow(hwnd, cls);
    }

    public WindowInfo? BuildWindowInfo(IntPtr hwnd, IntPtr fgHwnd)
    {
        if (!IsWindow(hwnd)) return null;
        string title = GetWindowTitle(hwnd);
        string cls = GetWindowClassName(hwnd);
        bool minimized = IsIconic(hwnd);
        RECT bounds = GetVisibleBounds(hwnd);
        GetWindowThreadProcessId(hwnd, out uint rawPid);
        int effectivePid = GetEffectiveWindowPid(hwnd);
        if (effectivePid <= 0) effectivePid = (int)rawPid;

        var (exePath, aumid, displayName) = GetProcessMetadata(effectivePid);
        if (string.IsNullOrEmpty(exePath) && rawPid != 0 && (int)rawPid != effectivePid)
        {
            var rawMeta = GetProcessMetadata((int)rawPid);
            if (string.IsNullOrEmpty(exePath)) exePath = rawMeta.ExePath;
            if (string.IsNullOrEmpty(aumid)) aumid = rawMeta.Aumid;
            if (string.IsNullOrEmpty(displayName)) displayName = rawMeta.DisplayName;
        }

        IntPtr owner = NativeMethods.GetWindow(hwnd, GW_OWNER);

        string canonicalApp = !string.IsNullOrEmpty(aumid)
            ? aumid
            : (!string.IsNullOrEmpty(exePath) ? exePath : $"pid:{effectivePid}");

        if (string.IsNullOrEmpty(displayName) && !string.IsNullOrEmpty(title))
            displayName = title;

        bool isElevated = IsProcessElevated(effectivePid) ||
                          (rawPid != 0 && (int)rawPid != effectivePid && IsProcessElevated((int)rawPid));
        bool isSystemOverlay = IsSystemOverlayWindow(cls, exePath);

        return new WindowInfo
        {
            Id = hwnd.ToInt64(),
            App = canonicalApp,
            DisplayName = displayName,
            Pid = effectivePid,
            Title = title,
            X = bounds.Left,
            Y = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            IsMinimized = minimized,
            IsForeground = hwnd == fgHwnd,
            OwnerWindowId = owner != IntPtr.Zero ? owner.ToInt64() : null,
            IsElevated = isElevated,
            IsSystemOverlay = isSystemOverlay
        };
    }

    public List<WindowInfo> ListWindows(
        string? query = null,
        int? pidFilter = null,
        bool includeMinimized = true,
        bool includeSystemOverlays = false)
    {
        var results = new List<WindowInfo>();
        IntPtr fg = GetForegroundWindow();

        int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vRight = vLeft + GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vBottom = vTop + GetSystemMetrics(SM_CYVIRTUALSCREEN);

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (IsWindowCloaked(hwnd)) return true;

            bool minimized = IsIconic(hwnd);
            if (minimized && !includeMinimized) return true;

            string cls = GetWindowClassName(hwnd);
            long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();

            // Never expose active Sense Reader Screen Curtain blackout window as a targetable app window.
            if (IsSenseReaderScreenCurtainWindow(hwnd, style, exStyle))
                return true;

            bool isTool = (exStyle & WS_EX_TOOLWINDOW) != 0 && (exStyle & WS_EX_APPWINDOW) == 0;
            bool isSysOverlayCandidate = false;

            if (IgnoredShellClasses.Contains(cls))
            {
                if (!includeSystemOverlays || !SystemOverlayClasses.Contains(cls))
                    return true;
                isSysOverlayCandidate = true;
            }
            else if (SystemOverlayClasses.Contains(cls))
            {
                if (!includeSystemOverlays)
                    return true;
                isSysOverlayCandidate = true;
            }
            else if (isTool)
            {
                if (!includeSystemOverlays)
                    return true;
            }

            string title = GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
            {
                // Allow untitled system overlays (e.g. Windows toast notification CoreWindow)
                // or untitled visible modal dialogs (#32770) only when includeSystemOverlays is requested.
                if (!includeSystemOverlays || (!isSysOverlayCandidate && !cls.Equals("#32770", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            if (!minimized)
            {
                var bounds = GetVisibleBounds(hwnd);
                if (bounds.Width < 30 || bounds.Height < 20) return true;
                // Skip off-screen parking helper windows (e.g. Overwolf at x=20000)
                if (bounds.Right <= vLeft - 500 || bounds.Left >= vRight + 500 ||
                    bounds.Bottom <= vTop - 500 || bounds.Top >= vBottom + 500)
                    return true;
            }

            // Build info (which unwraps UWP ApplicationFrameHost -> CoreWindow child PID)
            // BEFORE applying pidFilter so UWP PID filtering works accurately.
            var info = BuildWindowInfo(hwnd, fg);
            if (info == null) return true;
            var (exePathForFilter, _, _) = GetProcessMetadata(info.Pid);
            string exeNameForFilter = string.IsNullOrEmpty(exePathForFilter) ? "" : Path.GetFileName(exePathForFilter);
            if (info.App.EndsWith("TextInputHost.exe", StringComparison.OrdinalIgnoreCase) ||
                info.App.Contains("WindowsInternal.ComposableShell.Experiences.TextInput", StringComparison.OrdinalIgnoreCase) ||
                exeNameForFilter.Equals("TextInputHost.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (isSysOverlayCandidate ||
                (!string.IsNullOrEmpty(exeNameForFilter) && SystemOverlayProcesses.Contains(exeNameForFilter)))
            {
                info.IsSystemOverlay = true;
            }

            // When includeSystemOverlays=true and a tool window is not an actual system overlay or notification,
            // avoid flooding the list with hidden/background helper tool windows without titles.
            if (includeSystemOverlays && isTool && !info.IsSystemOverlay && string.IsNullOrWhiteSpace(info.Title))
                return true;

            if (pidFilter.HasValue && info.Pid != pidFilter.Value)
                return true;

            if (!string.IsNullOrWhiteSpace(query))
            {
                bool match = info.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || info.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || info.App.Contains(query, StringComparison.OrdinalIgnoreCase);
                if (!match) return true;
            }

            results.Add(info);
            return true;
        }, IntPtr.Zero);

        return results;
    }

    public List<WindowInfo> FindOwnedPopups(WindowInfo target)
    {
        var popups = new List<WindowInfo>();
        IntPtr targetHwnd = new(target.Id);
        IntPtr fg = GetForegroundWindow();
        int targetEffPid = target.Pid > 0 ? target.Pid : GetEffectiveWindowPid(targetHwnd);

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == targetHwnd) return true;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsWindowCloaked(hwnd)) return true;

            string cls = GetWindowClassName(hwnd);
            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            if (IsSenseReaderScreenCurtainWindow(hwnd, style, exStyle)) return true;

            IntPtr owner = NativeMethods.GetWindow(hwnd, GW_OWNER);
            IntPtr rootOwner = GetAncestor(hwnd, GA_ROOTOWNER);
            bool isOwnedByTarget = owner == targetHwnd || rootOwner == targetHwnd;

            int effPid = GetEffectiveWindowPid(hwnd);
            bool isTransientPopup = IsTransientPopupWindow(hwnd, cls);
            bool isSamePidPopup = targetEffPid > 0 && effPid == targetEffPid && isTransientPopup;

            if (!isOwnedByTarget && !isSamePidPopup) return true;

            var bounds = GetVisibleBounds(hwnd);
            if (bounds.Width < 16 || bounds.Height < 16) return true;

            // Ignore main sibling top-level windows unless directly owned
            if (!isOwnedByTarget)
            {
                bool isAppWin = (exStyle & WS_EX_APPWINDOW) != 0;
                if (isAppWin && !PopupClasses.Contains(cls)) return true;
                // Must overlap or be near the target window to qualify as transient UI
                bool overlaps = bounds.Left < target.X + target.Width + 200 &&
                                bounds.Right > target.X - 200 &&
                                bounds.Top < target.Y + target.Height + 200 &&
                                bounds.Bottom > target.Y - 200;
                if (!overlaps) return true;
            }

            var info = BuildWindowInfo(hwnd, fg);
            if (info != null)
                popups.Add(info);
            return true;
        }, IntPtr.Zero);

        return popups;
    }

    public WindowInfo GetWindow(long windowId)
    {
        IntPtr hwnd = new(windowId);
        if (!IsWindow(hwnd))
            throw new InvalidOperationException($"Window {windowId} no longer exists. Call computer_list_windows or computer_list_apps to select a fresh window.");
        if (!IsWindowVisible(hwnd) || IsWindowCloaked(hwnd))
            throw new InvalidOperationException($"Window {windowId} is hidden or cloaked. Refresh window list before interacting.");
        var info = BuildWindowInfo(hwnd, GetForegroundWindow());
        return info ?? throw new InvalidOperationException($"Could not inspect window {windowId}.");
    }

    public WindowInfo GetForegroundWindowInfo()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || !IsWindow(fg))
            throw new InvalidOperationException("No foreground window is currently active.");
        return BuildWindowInfo(fg, fg)
            ?? throw new InvalidOperationException("Failed to read foreground window metadata.");
    }

    private static bool IsForegroundMatch(IntPtr fgHwnd, IntPtr targetHwnd)
    {
        if (fgHwnd == IntPtr.Zero || targetHwnd == IntPtr.Zero)
            return false;
        if (fgHwnd == targetHwnd)
            return true;
        if (GetAncestor(fgHwnd, GA_ROOT) == targetHwnd)
            return true;
        if (NativeMethods.GetWindow(fgHwnd, GW_OWNER) == targetHwnd)
            return true;
        if (GetAncestor(fgHwnd, GA_ROOTOWNER) == targetHwnd)
            return true;
        return false;
    }

    public bool IsForegroundWindow(long windowId)
    {
        if (windowId == 0) return false;
        IntPtr hwnd = new(windowId);
        if (!IsWindow(hwnd)) return false;
        return IsForegroundMatch(GetForegroundWindow(), hwnd);
    }

    public WindowInfo ActivateWindow(long windowId)
    {
        if (IsDesktopLocked())
            throw new InvalidOperationException("Windows desktop is currently locked (LockApp). Ask the user to unlock the desktop before continuing.");

        IntPtr hwnd = new(windowId);
        if (!IsWindow(hwnd))
            throw new InvalidOperationException($"Window {windowId} no longer exists.");

        // Check hung state BEFORE calling any synchronous Win32 window activation/ShowWindow APIs.
        if (IsHungAppWindow(hwnd))
            throw new InvalidOperationException($"Window {windowId} is currently not responding (hung). Wait for the application to recover before activating.");

        // Do NOT blindly call ShowWindow(SW_SHOW) on hidden or cloaked windows.
        if (!IsWindowVisible(hwnd) || IsWindowCloaked(hwnd))
            throw new InvalidOperationException($"Window {windowId} is hidden or cloaked. Refresh window list before interacting.");

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
            Thread.Sleep(120);
        }

        if (!IsForegroundMatch(GetForegroundWindow(), hwnd))
        {
            AllowSetForegroundWindow(ASFW_ANY);
            SetForegroundWindow(hwnd);

            if (!IsForegroundMatch(GetForegroundWindow(), hwnd))
            {
                int targetEffPid = GetEffectiveWindowPid(hwnd);
                GetWindowThreadProcessId(hwnd, out uint targetRawPid);
                bool targetElevated = IsTargetHigherPrivilege(targetEffPid) ||
                                      (targetRawPid != 0 && (int)targetRawPid != targetEffPid && IsTargetHigherPrivilege((int)targetRawPid));

                // Avoid AttachThreadInput when target is elevated/higher-integrity or hung.
                if (!targetElevated && !IsHungAppWindow(hwnd))
                {
                    IntPtr fg = GetForegroundWindow();
                    uint fgThread = 0;
                    uint fgPid = 0;
                    bool fgSafeToAttach = false;
                    if (fg != IntPtr.Zero && IsWindow(fg) && !IsHungAppWindow(fg))
                    {
                        fgThread = GetWindowThreadProcessId(fg, out fgPid);
                        fgSafeToAttach = fgThread != 0 && !IsTargetHigherPrivilege((int)fgPid);
                    }

                    uint targetThread = GetWindowThreadProcessId(hwnd, out _);
                    uint curThread = GetCurrentThreadId();

                    bool attachedFg = fgSafeToAttach && fgThread != curThread && AttachThreadInput(curThread, fgThread, true);
                    bool attachedTarget = targetThread != 0 &&
                                          targetThread != curThread &&
                                          targetThread != fgThread &&
                                          AttachThreadInput(curThread, targetThread, true);
                    try
                    {
                        BringWindowToTop(hwnd);
                        SetForegroundWindow(hwnd);
                    }
                    finally
                    {
                        if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
                        if (attachedFg) AttachThreadInput(curThread, fgThread, false);
                    }
                }
            }

            // Wait briefly (up to ~150ms) and explicitly verify foreground transition.
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 150)
            {
                if (IsForegroundMatch(GetForegroundWindow(), hwnd))
                    break;
                Thread.Sleep(20);
            }
        }

        var info = GetWindow(windowId);
        info.IsForeground = IsForegroundMatch(GetForegroundWindow(), hwnd);
        return info;
    }

    // --- Occlusion & Screen Curtain Detection ---

    public sealed class PointOcclusionInfo
    {
        public bool IsTarget { get; set; }
        public long ActualWindowId { get; set; }
        public string ActualTitle { get; set; } = "";
        public string ActualClassName { get; set; } = "";
        public string ActualProcessName { get; set; } = "";
        public bool IsClickThroughOverlay { get; set; }
        public bool IsScreenCurtain { get; set; }
        public ScreenCurtainInfo? ScreenCurtain { get; set; }
    }

    internal static bool IsClickThroughOverlayStyle(long exStyle, bool hasLayeredAttrs, uint layeredFlags, byte layeredAlpha)
    {
        if ((exStyle & WS_EX_LAYERED) == 0)
            return false;
        if ((exStyle & WS_EX_TRANSPARENT) != 0)
            return true;
        return hasLayeredAttrs && (layeredFlags & LWA_ALPHA) != 0 && layeredAlpha == 0;
    }

    // Backward-compatible 6-arg overload retained for existing tests.
    internal static bool IsScreenCurtainCandidate(
        string? exeFileName,
        int width,
        int height,
        int monitorWidth,
        int monitorHeight,
        bool isClickThrough)
    {
        return IsScreenCurtainCandidate(
            exeFileName, width, height, monitorWidth, monitorHeight,
            isClickThrough, WS_EX_TOPMOST, 0L);
    }

    internal static bool IsScreenCurtainCandidate(
        string? exeFileName,
        int width,
        int height,
        int monitorWidth,
        int monitorHeight,
        bool isClickThrough,
        long exStyle,
        long style,
        int virtualWidth = 0,
        int virtualHeight = 0)
    {
        if (isClickThrough || width <= 0 || height <= 0)
            return false;

        if (string.IsNullOrWhiteSpace(exeFileName))
            return false;

        bool isSenseReader =
            exeFileName.Equals("xvsrd.exe", StringComparison.OrdinalIgnoreCase) ||
            exeFileName.Equals("xvsrdwow64.exe", StringComparison.OrdinalIgnoreCase);

        if (!isSenseReader)
            return false;

        // Require WS_EX_TOPMOST and borderless (no WS_CAPTION) so normal maximized
        // Sense Reader settings/help/OCR windows are never misclassified as a Screen Curtain.
        if ((exStyle & WS_EX_TOPMOST) == 0)
            return false;
        if ((style & WS_CAPTION) != 0)
            return false;

        bool coversMonitor = monitorWidth > 0 && monitorHeight > 0 &&
                             width >= monitorWidth * 0.85 && height >= monitorHeight * 0.85;
        bool coversVirtual = virtualWidth > 0 && virtualHeight > 0 &&
                             width >= virtualWidth * 0.85 && height >= virtualHeight * 0.85;

        return coversMonitor || coversVirtual;
    }

    public static bool IsClickThroughOverlay(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return false;

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        if ((exStyle & WS_EX_LAYERED) == 0)
            return false;

        bool hasAttrs = GetLayeredWindowAttributes(hwnd, out _, out byte alpha, out uint flags);
        return IsClickThroughOverlayStyle(exStyle, hasAttrs, flags, alpha);
    }

    private static RECT GetWindowMonitorRect(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && IsWindow(hwnd))
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(hMon, ref mi) && mi.rcMonitor.Width > 0 && mi.rcMonitor.Height > 0)
                    return mi.rcMonitor;
            }
        }

        int w = GetSystemMetrics(SM_CXSCREEN);
        int h = GetSystemMetrics(SM_CYSCREEN);
        if (w <= 0) w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        if (h <= 0) h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return new RECT { Left = 0, Top = 0, Right = w, Bottom = h };
    }

    private static (int Width, int Height) GetVirtualScreenSize()
    {
        int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return (w, h);
    }

    private bool IsSenseReaderScreenCurtainWindow(IntPtr hwnd, long style, long exStyle)
    {
        // Cheap style pre-check before touching OpenProcess / GetProcessMetadata.
        if ((exStyle & WS_EX_TOPMOST) == 0 || (style & WS_CAPTION) != 0)
            return false;

        if (IsClickThroughOverlay(hwnd))
            return false;

        var bounds = GetVisibleBounds(hwnd);
        var monRect = GetWindowMonitorRect(hwnd);
        var (virtW, virtH) = GetVirtualScreenSize();

        bool coversMonitor = monRect.Width > 0 && monRect.Height > 0 &&
                             bounds.Width >= monRect.Width * 0.85 && bounds.Height >= monRect.Height * 0.85;
        bool coversVirtual = virtW > 0 && virtH > 0 &&
                             bounds.Width >= virtW * 0.85 && bounds.Height >= virtH * 0.85;
        if (!coversMonitor && !coversVirtual)
            return false;

        GetWindowThreadProcessId(hwnd, out uint pid);
        var (exePath, _, _) = GetProcessMetadata((int)pid);
        string exeName = string.IsNullOrEmpty(exePath) ? "" : Path.GetFileName(exePath);
        return IsScreenCurtainCandidate(exeName, bounds.Width, bounds.Height, monRect.Width, monRect.Height, false, exStyle, style, virtW, virtH);
    }

    private static bool DoesRectCoverTargetMonitor(RECT candidate, RECT targetMon)
    {
        if (targetMon.Width <= 0 || targetMon.Height <= 0)
            return false;
        int interLeft = Math.Max(candidate.Left, targetMon.Left);
        int interTop = Math.Max(candidate.Top, targetMon.Top);
        int interRight = Math.Min(candidate.Right, targetMon.Right);
        int interBottom = Math.Min(candidate.Bottom, targetMon.Bottom);
        int interW = interRight - interLeft;
        int interH = interBottom - interTop;
        return interW >= targetMon.Width * 0.85 && interH >= targetMon.Height * 0.85;
    }

    private const long ScreenCurtainCacheTtlMs = 1500;
    private readonly object _curtainCacheLock = new();
    private readonly Dictionary<long, (long TimestampTicks, ScreenCurtainInfo? Info)> _curtainCache = new();

    internal void InvalidateScreenCurtainCache()
    {
        lock (_curtainCacheLock)
        {
            _curtainCache.Clear();
        }
    }

    public ScreenCurtainInfo? DetectScreenCurtain(long? targetWindowId = null)
    {
        long cacheKey = targetWindowId.GetValueOrDefault(0);
        long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_curtainCacheLock)
        {
            if (_curtainCache.TryGetValue(cacheKey, out var cached))
            {
                double elapsedMs = (nowTicks - cached.TimestampTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (elapsedMs >= 0 && elapsedMs < ScreenCurtainCacheTtlMs)
                {
                    if (cached.Info == null || cached.Info.WindowId == 0)
                        return cached.Info;

                    // O(1) liveness check for SenseReader curtain window so turning it off invalidates immediately.
                    IntPtr curtainHwnd = new(cached.Info.WindowId);
                    if (IsWindow(curtainHwnd) && IsWindowVisible(curtainHwnd) && !IsIconic(curtainHwnd))
                        return cached.Info;

                    _curtainCache.Remove(cacheKey);
                }
            }
        }

        ScreenCurtainInfo? detected = DetectScreenCurtainUncached(targetWindowId);
        lock (_curtainCacheLock)
        {
            if (_curtainCache.Count >= 16)
                _curtainCache.Clear();
            _curtainCache[cacheKey] = (System.Diagnostics.Stopwatch.GetTimestamp(), detected);
        }
        return detected;
    }

    private ScreenCurtainInfo? DetectScreenCurtainUncached(long? targetWindowId = null)
    {
        var (virtW, virtH) = GetVirtualScreenSize();
        RECT? targetMonRect = null;
        if (targetWindowId.HasValue && targetWindowId.Value != 0)
        {
            IntPtr targetHwnd = new(targetWindowId.Value);
            if (IsWindow(targetHwnd))
                targetMonRect = GetWindowMonitorRect(targetHwnd);
        }

        ScreenCurtainInfo? found = null;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsWindowCloaked(hwnd))
                return true;

            long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            if ((exStyle & WS_EX_TOPMOST) == 0)
                return true;

            long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            if ((style & WS_CAPTION) != 0)
                return true;

            if (IsClickThroughOverlay(hwnd))
                return true;

            var bounds = GetVisibleBounds(hwnd);
            var candMon = GetWindowMonitorRect(hwnd);

            bool coversCandMon = candMon.Width > 0 && candMon.Height > 0 &&
                                 bounds.Width >= candMon.Width * 0.85 && bounds.Height >= candMon.Height * 0.85;
            bool coversVirt = virtW > 0 && virtH > 0 &&
                              bounds.Width >= virtW * 0.85 && bounds.Height >= virtH * 0.85;
            if (!coversCandMon && !coversVirt)
                return true;

            if (targetMonRect.HasValue && !DoesRectCoverTargetMonitor(bounds, targetMonRect.Value) && !coversVirt)
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            var (exePath, _, _) = GetProcessMetadata((int)pid);
            string exeName = string.IsNullOrEmpty(exePath) ? "" : Path.GetFileName(exePath);

            if (IsScreenCurtainCandidate(exeName, bounds.Width, bounds.Height, candMon.Width, candMon.Height, false, exStyle, style, virtW, virtH))
            {
                found = new ScreenCurtainInfo
                {
                    Active = true,
                    Provider = "SenseReader",
                    Process = exeName,
                    WindowId = hwnd.ToInt64(),
                    ClassName = GetWindowClassName(hwnd),
                    BlocksMouseClicks = true,
                    ToggleShortcut = "Ctrl+Alt+\\",
                    StatusShortcut = "Insert+A"
                };
                return false;
            }
            return true;
        }, IntPtr.Zero);

        if (found != null)
            return found;

        return DetectNvdaScreenCurtain();
    }

    internal static bool ParseNvdaScreenCurtainEnabled(string iniContent)
    {
        if (string.IsNullOrWhiteSpace(iniContent))
            return false;

        bool inVision = false;
        bool inScreenCurtain = false;

        using var reader = new StringReader(iniContent);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) != null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                continue;

            if (line.StartsWith("[[[", StringComparison.Ordinal))
            {
                inScreenCurtain = false;
                continue;
            }
            if (line.StartsWith("[[", StringComparison.Ordinal) && line.EndsWith("]]", StringComparison.Ordinal))
            {
                string sub = line[2..^2].Trim();
                inScreenCurtain = inVision && sub.Equals("screenCurtain", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                string sec = line[1..^1].Trim();
                inVision = sec.Equals("vision", StringComparison.OrdinalIgnoreCase);
                inScreenCurtain = false;
                continue;
            }

            if (inScreenCurtain)
            {
                int eq = line.IndexOf('=');
                if (eq > 0)
                {
                    string key = line[..eq].Trim();
                    string val = line[(eq + 1)..].Trim();
                    if (key.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                    {
                        return val.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                               val.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                               val.Equals("yes", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
        }

        return false;
    }

    internal static bool TryReadNvdaIniShared(string iniPath, out string content)
    {
        content = "";
        if (string.IsNullOrWhiteSpace(iniPath) || !File.Exists(iniPath))
            return false;
        try
        {
            using var fs = new FileStream(iniPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            content = sr.ReadToEnd();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private ScreenCurtainInfo? DetectNvdaScreenCurtain()
    {
        Process[] nvdaProcs;
        try
        {
            nvdaProcs = Process.GetProcessesByName("nvda");
        }
        catch
        {
            return null;
        }

        if (nvdaProcs.Length == 0)
            return null;

        var candidateInis = new List<string>();
        string? customConfigDir = Environment.GetEnvironmentVariable("NVDA_CONFIG_PATH");
        if (!string.IsNullOrWhiteSpace(customConfigDir))
        {
            try
            {
                string customIni = Path.Combine(customConfigDir.Trim().Trim('"'), "nvda.ini");
                if (File.Exists(customIni))
                    candidateInis.Add(customIni);
            }
            catch { }
        }

        try
        {
            foreach (var p in nvdaProcs)
            {
                try
                {
                    var (exePath, _, _) = GetProcessMetadata(p.Id);
                    if (!string.IsNullOrEmpty(exePath))
                    {
                        string? dir = Path.GetDirectoryName(exePath);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            string portableIni = Path.Combine(dir, "userConfig", "nvda.ini");
                            if (File.Exists(portableIni) && !candidateInis.Contains(portableIni, StringComparer.OrdinalIgnoreCase))
                                candidateInis.Add(portableIni);
                        }
                    }
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in nvdaProcs)
            {
                try { p.Dispose(); } catch { }
            }
        }

        string appDataIni = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "nvda",
            "nvda.ini");
        if (File.Exists(appDataIni) && !candidateInis.Contains(appDataIni, StringComparer.OrdinalIgnoreCase))
            candidateInis.Add(appDataIni);

        foreach (string iniPath in candidateInis)
        {
            if (TryReadNvdaIniShared(iniPath, out string content) &&
                ParseNvdaScreenCurtainEnabled(content))
            {
                return new ScreenCurtainInfo
                {
                    Active = true,
                    Provider = "NVDA",
                    Process = "nvda.exe",
                    WindowId = 0,
                    ClassName = "MagnificationAPI",
                    BlocksMouseClicks = false,
                    ToggleShortcut = "NVDA+Ctrl+Esc",
                    StatusShortcut = null
                };
            }
        }

        return null;
    }

    private bool IsMatchForTarget(IntPtr root, IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero || root == IntPtr.Zero)
            return false;
        if (root == targetHwnd) return true;
        if (NativeMethods.GetWindow(root, GW_OWNER) == targetHwnd) return true;
        if (GetAncestor(root, GA_ROOTOWNER) == targetHwnd) return true;

        int targetEffPid = GetEffectiveWindowPid(targetHwnd);
        int hitEffPid = GetEffectiveWindowPid(root);
        if (targetEffPid > 0 && targetEffPid == hitEffPid)
        {
            string cls = GetWindowClassName(root);
            if (IsTransientPopupWindow(root, cls))
                return true;
        }
        return false;
    }

    public PointOcclusionInfo InspectPointOcclusion(long targetWindowId, int screenX, int screenY)
    {
        IntPtr targetHwnd = new(targetWindowId);
        IntPtr hit = WindowFromPoint(new POINT { X = screenX, Y = screenY });
        if (hit == IntPtr.Zero)
        {
            return new PointOcclusionInfo { IsTarget = false };
        }

        IntPtr root = GetAncestor(hit, GA_ROOT);
        if (root == IntPtr.Zero) root = hit;

        if (targetHwnd != IntPtr.Zero && IsMatchForTarget(root, targetHwnd))
        {
            return new PointOcclusionInfo
            {
                IsTarget = true,
                ActualWindowId = root.ToInt64(),
                ActualTitle = GetWindowTitle(root),
                ActualClassName = GetWindowClassName(root)
            };
        }

        // If WindowFromPoint landed on a click-through overlay (WS_EX_LAYERED + WS_EX_TRANSPARENT or alpha=0),
        // walk top-level windows in Z-order to find the topmost window that actually receives clicks at (screenX, screenY).
        // Keep Shell_TrayWnd/Shell_SecondaryTrayWnd (taskbar can legitimately occlude) and skip WS_DISABLED windows.
        if (IsClickThroughOverlay(root))
        {
            IntPtr resolved = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsWindowCloaked(hwnd))
                    return true;

                string cls = GetWindowClassName(hwnd);
                if (HitTestIgnoredClasses.Contains(cls))
                    return true;
                if (IsClickThroughOverlay(hwnd))
                    return true;

                long candStyle = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
                var b = GetVisibleBounds(hwnd);
                if ((candStyle & WS_DISABLED) != 0)
                {
                    // Skip WS_DISABLED windows EXCEPT an active Sense Reader Screen Curtain which intentionally blocks clicks.
                    GetWindowThreadProcessId(hwnd, out uint candPid);
                    var (candExePath, _, _) = GetProcessMetadata((int)candPid);
                    string candExe = string.IsNullOrEmpty(candExePath) ? "" : Path.GetFileName(candExePath);
                    long candExStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                    var candMon = GetWindowMonitorRect(hwnd);
                    var (candVirtW, candVirtH) = GetVirtualScreenSize();
                    if (!IsScreenCurtainCandidate(candExe, b.Width, b.Height, candMon.Width, candMon.Height,
                            false, candExStyle, candStyle, candVirtW, candVirtH))
                    {
                        return true;
                    }
                }

                if (screenX >= b.Left && screenX < b.Right && screenY >= b.Top && screenY < b.Bottom)
                {
                    resolved = hwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (resolved != IntPtr.Zero)
            {
                root = resolved;
                if (targetHwnd != IntPtr.Zero && IsMatchForTarget(root, targetHwnd))
                {
                    return new PointOcclusionInfo
                    {
                        IsTarget = true,
                        ActualWindowId = root.ToInt64(),
                        ActualTitle = GetWindowTitle(root),
                        ActualClassName = GetWindowClassName(root)
                    };
                }
            }
        }

        string actualTitle = GetWindowTitle(root);
        string actualClass = GetWindowClassName(root);
        GetWindowThreadProcessId(root, out uint actualPid);
        var (exePath, _, _) = GetProcessMetadata((int)actualPid);
        string exeName = string.IsNullOrEmpty(exePath) ? "" : Path.GetFileName(exePath);
        bool clickThrough = IsClickThroughOverlay(root);
        long rootExStyle = GetWindowLongPtr(root, GWL_EXSTYLE).ToInt64();
        long rootStyle = GetWindowLongPtr(root, GWL_STYLE).ToInt64();
        var bounds = GetVisibleBounds(root);
        var monRect = GetWindowMonitorRect(root);
        var (virtW, virtH) = GetVirtualScreenSize();
        bool isCurtain = IsScreenCurtainCandidate(
            exeName, bounds.Width, bounds.Height, monRect.Width, monRect.Height,
            clickThrough, rootExStyle, rootStyle, virtW, virtH);

        ScreenCurtainInfo? curtainInfo = isCurtain
            ? new ScreenCurtainInfo
            {
                Active = true,
                Provider = "SenseReader",
                Process = exeName,
                WindowId = root.ToInt64(),
                ClassName = actualClass,
                BlocksMouseClicks = true,
                ToggleShortcut = "Ctrl+Alt+\\",
                StatusShortcut = "Insert+A"
            }
            : null;

        return new PointOcclusionInfo
        {
            IsTarget = false,
            ActualWindowId = root.ToInt64(),
            ActualTitle = actualTitle,
            ActualClassName = actualClass,
            ActualProcessName = exeName,
            IsClickThroughOverlay = clickThrough,
            IsScreenCurtain = isCurtain,
            ScreenCurtain = curtainInfo
        };
    }

    public bool IsPointOnTargetWindow(long targetWindowId, int screenX, int screenY, out long actualWindowId, out string actualTitle)
    {
        var info = InspectPointOcclusion(targetWindowId, screenX, screenY);
        actualWindowId = info.ActualWindowId;
        actualTitle = info.ActualTitle;
        return info.IsTarget;
    }

    // --- App Enumeration & Hardened Launching ---

    public List<AppInfo> ListApps(string? query = null, bool includeInstalled = true)
    {
        var openWindows = ListWindows(null, null, includeMinimized: true);
        var appsByKey = new Dictionary<string, AppInfo>(StringComparer.OrdinalIgnoreCase);

        // 1. Group currently open windows into running apps
        foreach (var win in openWindows)
        {
            string key = win.App;
            if (!appsByKey.TryGetValue(key, out var app))
            {
                app = new AppInfo
                {
                    Id = win.App,
                    DisplayName = !string.IsNullOrWhiteSpace(win.DisplayName) ? win.DisplayName : Path.GetFileNameWithoutExtension(win.App),
                    IsRunning = true,
                    Source = "running",
                    Windows = new List<WindowInfo>()
                };
                appsByKey[key] = app;
            }
            app.Windows.Add(win);
        }

        // 2. Enumerate installed Start Menu / Store apps via FOLDERID_AppsFolder
        if (includeInstalled)
        {
            foreach (var (displayName, appId) in EnumerateAppsFolder())
            {
                if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(displayName))
                    continue;

                AppInfo? matched = null;
                if (appsByKey.TryGetValue(appId, out var direct))
                {
                    matched = direct;
                }
                else
                {
                    foreach (var existing in appsByKey.Values)
                    {
                        if (existing.IsRunning &&
                            (existing.Id.Equals(appId, StringComparison.OrdinalIgnoreCase) ||
                             existing.DisplayName.Equals(displayName, StringComparison.OrdinalIgnoreCase) ||
                             (!appId.Contains('!') && existing.Id.EndsWith("\\" + Path.GetFileName(appId), StringComparison.OrdinalIgnoreCase))))
                        {
                            matched = existing;
                            break;
                        }
                    }
                }

                if (matched != null)
                {
                    if (string.IsNullOrWhiteSpace(matched.DisplayName))
                        matched.DisplayName = displayName;
                }
                else if (!appsByKey.ContainsKey(appId))
                {
                    appsByKey[appId] = new AppInfo
                    {
                        Id = appId,
                        DisplayName = displayName,
                        IsRunning = false,
                        Source = "apps_folder",
                        Windows = new List<WindowInfo>()
                    };
                }
            }
        }

        IEnumerable<AppInfo> result = appsByKey.Values;
        if (!string.IsNullOrWhiteSpace(query))
        {
            result = result.Where(a =>
                a.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                a.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                a.Windows.Any(w => w.Title.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        return result
            .OrderByDescending(a => a.IsRunning)
            .ThenByDescending(a => a.Windows.Count)
            .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<(string DisplayName, string AppId)> EnumerateAppsFolder()
    {
        var list = new List<(string, string)>();
        try
        {
            Guid folderId = FOLDERID_AppsFolder;
            Guid iidShellItem = IID_IShellItem;
            int hr = SHGetKnownFolderItem(ref folderId, 0, IntPtr.Zero, ref iidShellItem, out IShellItem appsFolder);
            if (hr != 0 || appsFolder == null) return list;

            try
            {
                Guid bhid = BHID_EnumItems;
                Guid iidEnum = IID_IEnumShellItems;
                appsFolder.BindToHandler(IntPtr.Zero, ref bhid, ref iidEnum, out object enumObj);
                if (enumObj is IEnumShellItems enumerator)
                {
                    try
                    {
                        while (enumerator.Next(1, out IShellItem item, out uint fetched) == 0 && fetched == 1)
                        {
                            try
                            {
                                item.GetDisplayName(SIGDN_NORMALDISPLAY, out string name);
                                item.GetDisplayName(SIGDN_PARENTRELATIVEPARSING, out string parsingId);
                                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(parsingId))
                                    list.Add((name.Trim(), parsingId.Trim()));
                            }
                            catch { }
                            finally
                            {
                                Marshal.ReleaseComObject(item);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(enumerator);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(appsFolder);
            }
        }
        catch { }
        return list;
    }

    internal static bool IsUncOrDevicePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string p = path.Trim();
        return p.StartsWith(@"\\", StringComparison.Ordinal) ||
               p.StartsWith("//", StringComparison.Ordinal) ||
               p.StartsWith(@"\??\", StringComparison.Ordinal);
    }

    internal static bool IsBlockedInterpreterExe(string exeNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(exeNameOrPath)) return false;
        string clean = exeNameOrPath.Trim().TrimEnd('.', ' ');
        string fileName = Path.GetFileName(clean);
        if (BlockedInterpreterExes.Contains(fileName))
            return true;
        // Also catch extensionless interpreter names like "powershell" / "cmd"
        if (!fileName.Contains('.') && BlockedInterpreterExes.Contains(fileName + ".exe"))
            return true;
        return false;
    }

    internal static bool IsBlockedAppsFolderEntry(string appId, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(appId))
            return false;

        string trimmedId = appId.Trim();
        if (IsBlockedInterpreterExe(trimmedId))
            return true;

        int bangIdx = trimmedId.IndexOf('!');
        if (bangIdx >= 0)
        {
            string beforeBang = trimmedId[..bangIdx];
            string afterBang = trimmedId[(bangIdx + 1)..];
            if (IsBlockedInterpreterExe(beforeBang) || IsBlockedInterpreterExe(afterBang))
                return true;
        }

        string ext = Path.GetExtension(trimmedId.TrimEnd('.', ' '));
        if (!string.IsNullOrEmpty(ext) && BlockedScriptExtensions.Contains(ext) &&
            !ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Catch Start Menu shortcuts and UWP AUMIDs pointing to terminals, shells, explorers, or script interpreters.
        string lowerId = trimmedId.ToLowerInvariant();
        if (lowerId.Contains("powershell", StringComparison.Ordinal) ||
            lowerId.Contains(@"\cmd.exe", StringComparison.Ordinal) ||
            lowerId.Contains("command prompt", StringComparison.Ordinal) ||
            lowerId.Contains("windowsterminal", StringComparison.Ordinal) ||
            lowerId.Contains("wscript.exe", StringComparison.Ordinal) ||
            lowerId.Contains("cscript.exe", StringComparison.Ordinal) ||
            lowerId.Contains("mshta.exe", StringComparison.Ordinal) ||
            lowerId.Contains("explorer.exe", StringComparison.Ordinal) ||
            lowerId.Contains("microsoft.windows.explorer", StringComparison.Ordinal) ||
            lowerId.Contains("git-bash", StringComparison.Ordinal) ||
            lowerId.Contains("git bash", StringComparison.Ordinal) ||
            lowerId.Contains("canonicalgrouplimited.ubuntu", StringComparison.Ordinal) ||
            lowerId.Contains("thedubproject.debian", StringComparison.Ordinal) ||
            lowerId.Contains("kalilinux", StringComparison.Ordinal) ||
            lowerId.Contains("pythonsoftwarefoundation.python", StringComparison.Ordinal) ||
            lowerId.Contains(@"\python.exe", StringComparison.Ordinal) ||
            lowerId.Contains(@"\node.exe", StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            string lowerDisp = displayName.Trim().ToLowerInvariant();
            if (lowerDisp is "command prompt" or "명령 프롬프트" or "terminal" or "windows terminal" or "터미널"
                    or "file explorer" or "windows explorer" or "파일 탐색기" or "git bash" or "wsl"
                    or "ubuntu" or "debian" or "kali linux" or "node.js" ||
                lowerDisp.Contains("powershell", StringComparison.Ordinal) ||
                lowerDisp.Contains("windows terminal", StringComparison.Ordinal) ||
                lowerDisp.Contains("command prompt", StringComparison.Ordinal) ||
                lowerDisp.Contains("명령 프롬프트", StringComparison.Ordinal) ||
                lowerDisp.Contains("git bash", StringComparison.Ordinal) ||
                lowerDisp.StartsWith("python ", StringComparison.Ordinal) ||
                lowerDisp.StartsWith("ubuntu", StringComparison.Ordinal) ||
                lowerDisp.StartsWith("wsl", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static string? ResolveLocalExePath(string appId)
    {
        string trimmed = appId.Trim();
        if (IsUncOrDevicePath(trimmed))
            throw new InvalidOperationException("Launching UNC or device paths is blocked for security.");

        if (trimmed.IndexOfAny(new[] { '\0', '\r', '\n', '"', '|', '&', ';', '<', '>' }) >= 0)
            throw new InvalidOperationException("Executable path contains disallowed control or shell characters.");

        // Reject NTFS Alternate Data Streams (e.g. C:\app.exe:stream)
        int colonAfterDrive = trimmed.IndexOf(':', trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' ? 2 : 0);
        if (colonAfterDrive >= 0)
            throw new InvalidOperationException("Alternate data streams and URI schemes are not allowed in direct executable paths.");

        string normalizedCheck = trimmed.TrimEnd('.', ' ');
        string ext = Path.GetExtension(normalizedCheck);
        if (!string.IsNullOrEmpty(ext) && BlockedScriptExtensions.Contains(ext))
            throw new InvalidOperationException($"Launching '{ext}' script/shell/shortcut files is blocked. Launch an installed app ID or local .exe application instead.");

        if (!ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        if (IsBlockedInterpreterExe(normalizedCheck))
            throw new InvalidOperationException($"Launching shell/script interpreter '{Path.GetFileName(normalizedCheck)}' is blocked by security policy.");

        bool hasDirSeparator = trimmed.IndexOfAny(new[] { '\\', '/' }) >= 0 || (trimmed.Length >= 2 && trimmed[1] == ':');
        if (hasDirSeparator)
        {
            string fullPath = Path.GetFullPath(trimmed);
            if (IsUncOrDevicePath(fullPath))
                throw new InvalidOperationException("Launching UNC or device paths is blocked for security.");
            if (!Path.GetExtension(fullPath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Only local .exe executables may be launched directly.");
            if (IsBlockedInterpreterExe(fullPath))
                throw new InvalidOperationException($"Launching shell/script interpreter '{Path.GetFileName(fullPath)}' is blocked by security policy.");
            return File.Exists(fullPath) ? fullPath : null;
        }

        // Bare .exe name: search local Windows/System32/PATH directories (skipping UNC entries)
        var searchDirs = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows)
        };
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string rawDir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (dir.Length == 0 || !Path.IsPathRooted(dir) || IsUncOrDevicePath(dir)) continue;
                searchDirs.Add(dir);
            }
        }

        foreach (string dir in searchDirs)
        {
            try
            {
                string candidate = Path.Combine(dir, trimmed);
                if (!IsUncOrDevicePath(candidate) && File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch { }
        }

        return null;
    }

    internal static void ParseArgumentsIntoList(string? arguments, Collection<string> target)
    {
        if (string.IsNullOrWhiteSpace(arguments))
            return;

        if (arguments.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
            throw new ArgumentException("arguments must not contain NUL or newline characters.");

        // Standard Windows MSVCRT CommandLineToArgvW rules for backslashes and quotes.
        var current = new StringBuilder();
        bool inQuotes = false;
        bool hasToken = false;
        int i = 0;

        while (i < arguments.Length)
        {
            char c = arguments[i];

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (hasToken)
                {
                    target.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                i++;
                continue;
            }

            if (c == '\\')
            {
                int slashCount = 0;
                while (i < arguments.Length && arguments[i] == '\\')
                {
                    slashCount++;
                    i++;
                }

                if (i < arguments.Length && arguments[i] == '"')
                {
                    current.Append('\\', slashCount / 2);
                    if ((slashCount % 2) == 1)
                    {
                        current.Append('"');
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                    hasToken = true;
                    i++;
                }
                else
                {
                    current.Append('\\', slashCount);
                    hasToken = true;
                }
                continue;
            }

            if (c == '"')
            {
                if (inQuotes && i + 1 < arguments.Length && arguments[i + 1] == '"')
                {
                    current.Append('"');
                    i += 2;
                }
                else
                {
                    inQuotes = !inQuotes;
                    i++;
                }
                hasToken = true;
                continue;
            }

            current.Append(c);
            hasToken = true;
            i++;
        }

        if (hasToken)
            target.Add(current.ToString());
    }

    private bool DoesWindowMatchLaunchedApp(
        WindowInfo w,
        int? launchedPid,
        string? expectedExeName,
        string? expectedAppId,
        string? expectedDisplayName)
    {
        if (launchedPid.HasValue && w.Pid == launchedPid.Value)
            return true;

        if (!string.IsNullOrEmpty(expectedAppId))
        {
            if (w.App.Equals(expectedAppId, StringComparison.OrdinalIgnoreCase))
                return true;

            int bang = expectedAppId.IndexOf('!');
            if (bang > 0)
            {
                string pkgFamily = expectedAppId[..bang];
                if (w.App.StartsWith(pkgFamily + "!", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        if (!string.IsNullOrEmpty(expectedExeName))
        {
            string expectedStem = Path.GetFileNameWithoutExtension(expectedExeName);
            string winFileName = "";
            try { winFileName = Path.GetFileName(w.App); } catch { }
            if (!string.IsNullOrEmpty(winFileName) &&
                winFileName.Equals(expectedExeName, StringComparison.OrdinalIgnoreCase))
                return true;

            string winStem = Path.GetFileNameWithoutExtension(winFileName);
            if (expectedStem.Length >= 3 && !string.IsNullOrEmpty(winStem) &&
                winStem.Equals(expectedStem, StringComparison.OrdinalIgnoreCase))
                return true;

            // Handle Windows 11 execution-alias / Store redirectors (e.g. notepad.exe -> WindowsApps\...\Notepad.exe
            // where WindowInfo.App stores the AUMID rather than the underlying exe path).
            if (w.Pid > 0)
            {
                var (procExePath, _, _) = GetProcessMetadata(w.Pid);
                if (!string.IsNullOrEmpty(procExePath))
                {
                    string procFileName = Path.GetFileName(procExePath);
                    if (procFileName.Equals(expectedExeName, StringComparison.OrdinalIgnoreCase))
                        return true;
                    string procStem = Path.GetFileNameWithoutExtension(procFileName);
                    if (expectedStem.Length >= 3 && !string.IsNullOrEmpty(procStem) &&
                        procStem.Equals(expectedStem, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }

        if (!string.IsNullOrEmpty(expectedDisplayName) && expectedDisplayName.Length >= 2)
        {
            if (w.DisplayName.Equals(expectedDisplayName, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public (bool Launched, string LaunchMethod, List<WindowInfo> Windows) LaunchApp(
        string appId,
        string? arguments = null,
        int waitMs = 3000,
        CancellationToken ct = default)
    {
        return LaunchAppAsync(appId, arguments, waitMs, ct).GetAwaiter().GetResult();
    }

    public async Task<(bool Launched, string LaunchMethod, List<WindowInfo> Windows)> LaunchAppAsync(
        string appId,
        string? arguments = null,
        int waitMs = 3000,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(appId))
            throw new ArgumentException("app is required.");

        string trimmed = appId.Trim();
        if (IsUncOrDevicePath(trimmed))
            throw new InvalidOperationException("Launching UNC or device paths is blocked for security.");
        if (trimmed.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
            throw new ArgumentException("app contains disallowed control characters.");

        // Block dangerous script/shell/shortcut extensions upfront unless explicitly matched as a safe AppsFolder entry.
        string rawExt = Path.GetExtension(trimmed.TrimEnd('.', ' '));
        bool isRootedPath = Path.IsPathRooted(trimmed) ||
                            (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':');

        if (!string.IsNullOrEmpty(rawExt) && BlockedScriptExtensions.Contains(rawExt))
        {
            // Only allow .lnk if it is an exact registered Start Menu AppsFolder ID (never an arbitrary file path!).
            if (isRootedPath || !rawExt.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Launching '{rawExt}' files is blocked for security. Use a registered Start Menu app ID (computer_list_apps) or a local .exe application.");
            }
        }

        string method;
        int? launchedPid = null;
        string? expectedExeName = null;
        string? expectedAppId = null;
        string? expectedDisplayName = null;

        // 1. Check registered Start Menu / AppsFolder entries first (unless a rooted local .exe path was given).
        (string DisplayName, string AppId)? appsFolderMatch = null;
        if (!isRootedPath)
        {
            foreach (var entry in EnumerateAppsFolder())
            {
                if (entry.AppId.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    appsFolderMatch = entry;
                    break;
                }
            }
        }

        var beforeIds = new HashSet<long>(ListWindows().Select(w => w.Id));
        bool startedCleanly = false;

        if (appsFolderMatch.HasValue)
        {
            var matched = appsFolderMatch.Value;
            if (IsBlockedAppsFolderEntry(matched.AppId, matched.DisplayName))
                throw new InvalidOperationException($"Launching shell/script interpreter '{matched.DisplayName}' ({matched.AppId}) is blocked by security policy.");

            if (!string.IsNullOrWhiteSpace(arguments))
                throw new ArgumentException("Passing 'arguments' is not supported for AppsFolder/Start Menu app IDs. Omit 'arguments' or launch a local .exe directly.");

            method = "apps_folder";
            expectedAppId = matched.AppId;
            expectedDisplayName = matched.DisplayName;
            if (matched.AppId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                expectedExeName = Path.GetFileName(matched.AppId);

            string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var psi = new ProcessStartInfo
            {
                FileName = explorerPath,
                UseShellExecute = false
            };
            psi.ArgumentList.Add($"shell:AppsFolder\\{matched.AppId}");

            try
            {
                using var proc = Process.Start(psi);
                startedCleanly = proc != null;
            }
            catch
            {
                startedCleanly = false;
            }
        }
        else if (rawExt.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string? resolvedExe = ResolveLocalExePath(trimmed);
            if (resolvedExe == null)
                return (false, "process_start", new List<WindowInfo>());

            method = "process_start";
            expectedExeName = Path.GetFileName(resolvedExe);
            expectedAppId = resolvedExe;
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(resolvedExe);
                if (!string.IsNullOrWhiteSpace(vi.ProductName))
                    expectedDisplayName = vi.ProductName.Trim();
            }
            catch { }

            var psi = new ProcessStartInfo
            {
                FileName = resolvedExe,
                UseShellExecute = false
            };
            ParseArgumentsIntoList(arguments, psi.ArgumentList);

            try
            {
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    startedCleanly = true;
                    try { launchedPid = proc.Id; } catch { }
                }
            }
            catch
            {
                startedCleanly = false;
            }
        }
        else if (StrictUwpAumidRegex.IsMatch(trimmed))
        {
            if (IsBlockedAppsFolderEntry(trimmed, null))
                throw new InvalidOperationException($"Launching blocked app ID '{trimmed}' is not allowed.");

            throw new InvalidOperationException(
                $"App ID '{trimmed}' is not registered in Start Menu / AppsFolder. Call computer_list_apps to list allowed installed apps.");
        }
        else
        {
            throw new InvalidOperationException(
                $"App '{trimmed}' is not a registered Start Menu / AppsFolder app ID or a valid local .exe executable. Call computer_list_apps to list allowed apps.");
        }

        if (!startedCleanly)
            return (false, method, new List<WindowInfo>());

        var foundWindows = new List<WindowInfo>();
        var sw = Stopwatch.StartNew();
        int cap = Math.Clamp(waitMs, 200, 15000);
        while (sw.ElapsedMilliseconds < cap)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            var current = ListWindows();

            // Attribute ONLY newly opened windows matching the launched process/app (never unrelated popups).
            var newlyOpened = current
                .Where(w => !beforeIds.Contains(w.Id) &&
                            DoesWindowMatchLaunchedApp(w, launchedPid, expectedExeName, expectedAppId, expectedDisplayName))
                .ToList();
            if (newlyOpened.Count > 0)
            {
                foundWindows = newlyOpened;
                break;
            }

            if (launchedPid.HasValue)
            {
                var byPid = current.Where(w => w.Pid == launchedPid.Value).ToList();
                if (byPid.Count > 0)
                {
                    foundWindows = byPid;
                    break;
                }
            }
        }

        // If the app was single-instance and focused an existing window, return strictly matching windows only.
        if (foundWindows.Count == 0)
        {
            var current = ListWindows();
            foundWindows = current
                .Where(w => DoesWindowMatchLaunchedApp(w, launchedPid, expectedExeName, expectedAppId, expectedDisplayName))
                .ToList();
        }

        return (foundWindows.Count > 0, method, foundWindows);
    }
}
