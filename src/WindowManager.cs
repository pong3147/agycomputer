using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer;

public sealed class WindowManager
{
    private readonly ConcurrentDictionary<string, string> _exeDisplayNameCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> IgnoredShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "DV2ControlHost", "MsgrIMEWindowClass", "SysShadow", "Button",
        "Windows.UI.Core.CoreWindow", "ApplicationFrameInputSinkWindow",
        "ForegroundStaging", "EdgeUiInputTopWndClass", "NativeHWNDHost"
    };

    private static readonly HashSet<string> PopupClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "#32768", "ComboLBox", "DropDown", "Popup", "Net UI Tool Window",
        "Xaml_WindowedPopupClass", "Chrome_WidgetWin_1", "Chrome_WidgetWin_2",
        "MozillaDropShadowWindowClass", "tooltips_class32"
    };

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

    public WindowInfo? BuildWindowInfo(IntPtr hwnd, IntPtr fgHwnd)
    {
        if (!IsWindow(hwnd)) return null;
        string title = GetWindowTitle(hwnd);
        bool minimized = IsIconic(hwnd);
        RECT bounds = GetVisibleBounds(hwnd);
        GetWindowThreadProcessId(hwnd, out uint pid);
        var (exePath, aumid, displayName) = GetProcessMetadata((int)pid);

        // Unwrap UWP/Store apps hosted inside ApplicationFrameHost.exe to get the real child app PID & AUMID
        if (!string.IsNullOrEmpty(exePath) &&
            Path.GetFileName(exePath).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
        {
            uint realPid = 0;
            EnumChildWindows(hwnd, (child, _) =>
            {
                GetWindowThreadProcessId(child, out uint cPid);
                if (cPid != 0 && cPid != pid)
                {
                    realPid = cPid;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (realPid != 0)
            {
                var inner = GetProcessMetadata((int)realPid);
                pid = realPid;
                if (!string.IsNullOrEmpty(inner.ExePath)) exePath = inner.ExePath;
                if (!string.IsNullOrEmpty(inner.Aumid)) aumid = inner.Aumid;
                if (!string.IsNullOrEmpty(inner.DisplayName)) displayName = inner.DisplayName;
            }
        }

        IntPtr owner = NativeMethods.GetWindow(hwnd, GW_OWNER);

        string canonicalApp = !string.IsNullOrEmpty(aumid)
            ? aumid
            : (!string.IsNullOrEmpty(exePath) ? exePath : $"pid:{pid}");

        if (string.IsNullOrEmpty(displayName) && !string.IsNullOrEmpty(title))
            displayName = title;

        return new WindowInfo
        {
            Id = hwnd.ToInt64(),
            App = canonicalApp,
            DisplayName = displayName,
            Pid = (int)pid,
            Title = title,
            X = bounds.Left,
            Y = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            IsMinimized = minimized,
            IsForeground = hwnd == fgHwnd,
            OwnerWindowId = owner != IntPtr.Zero ? owner.ToInt64() : null
        };
    }

    public List<WindowInfo> ListWindows(string? query = null, int? pidFilter = null, bool includeMinimized = true)
    {
        var results = new List<WindowInfo>();
        IntPtr fg = GetForegroundWindow();

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (IsWindowCloaked(hwnd)) return true;

            bool minimized = IsIconic(hwnd);
            if (minimized && !includeMinimized) return true;

            string cls = GetWindowClassName(hwnd);
            if (IgnoredShellClasses.Contains(cls)) return true;

            long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            bool isTool = (exStyle & WS_EX_TOOLWINDOW) != 0 && (exStyle & WS_EX_APPWINDOW) == 0;
            if (isTool) return true;

            string title = GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;

            if (!minimized)
            {
                var bounds = GetVisibleBounds(hwnd);
                if (bounds.Width < 30 || bounds.Height < 20) return true;
                // Skip off-screen parking helper windows (e.g. Overwolf at x=20000)
                int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
                int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
                int vRight = vLeft + GetSystemMetrics(SM_CXVIRTUALSCREEN);
                int vBottom = vTop + GetSystemMetrics(SM_CYVIRTUALSCREEN);
                if (bounds.Right <= vLeft - 500 || bounds.Left >= vRight + 500 ||
                    bounds.Bottom <= vTop - 500 || bounds.Top >= vBottom + 500)
                    return true;
            }

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pidFilter.HasValue && (int)pid != pidFilter.Value) return true;

            var info = BuildWindowInfo(hwnd, fg);
            if (info == null) return true;
            if (info.App.EndsWith("TextInputHost.exe", StringComparison.OrdinalIgnoreCase)) return true;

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

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == targetHwnd) return true;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsWindowCloaked(hwnd)) return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            IntPtr owner = NativeMethods.GetWindow(hwnd, GW_OWNER);
            string cls = GetWindowClassName(hwnd);

            bool isOwnedByTarget = owner == targetHwnd;
            bool isSamePidPopup = (int)pid == target.Pid && (PopupClasses.Contains(cls) || owner != IntPtr.Zero);

            if (!isOwnedByTarget && !isSamePidPopup) return true;

            var bounds = GetVisibleBounds(hwnd);
            if (bounds.Width < 16 || bounds.Height < 16) return true;

            // Ignore main sibling top-level windows with titles unless directly owned
            if (!isOwnedByTarget)
            {
                long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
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

    public WindowInfo ActivateWindow(long windowId)
    {
        if (IsDesktopLocked())
            throw new InvalidOperationException("Windows desktop is currently locked (LockApp). Ask the user to unlock the desktop before continuing.");

        IntPtr hwnd = new(windowId);
        if (!IsWindow(hwnd))
            throw new InvalidOperationException($"Window {windowId} no longer exists.");

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
            Thread.Sleep(120);
        }

        if (GetForegroundWindow() != hwnd)
        {
            IntPtr fg = GetForegroundWindow();
            uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            uint targetThread = GetWindowThreadProcessId(hwnd, out _);
            uint curThread = GetCurrentThreadId();

            AllowSetForegroundWindow(ASFW_ANY);

            bool attachedFg = fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true);
            bool attachedTarget = targetThread != 0 && targetThread != curThread && AttachThreadInput(curThread, targetThread, true);
            try
            {
                BringWindowToTop(hwnd);
                ShowWindow(hwnd, SW_SHOW);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
                if (attachedFg) AttachThreadInput(curThread, fgThread, false);
            }

            // Wait briefly for Windows focus transition
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 250)
            {
                IntPtr nowFg = GetForegroundWindow();
                if (nowFg == hwnd || NativeMethods.GetWindow(nowFg, GW_OWNER) == hwnd)
                    break;
                Thread.Sleep(25);
            }
        }

        return GetWindow(windowId);
    }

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

    internal static bool IsScreenCurtainCandidate(
        string? exeFileName,
        int width,
        int height,
        int monitorWidth,
        int monitorHeight,
        bool isClickThrough)
    {
        if (isClickThrough || monitorWidth <= 0 || monitorHeight <= 0)
            return false;

        if (string.IsNullOrWhiteSpace(exeFileName))
            return false;

        bool isSenseReader =
            exeFileName.Equals("xvsrd.exe", StringComparison.OrdinalIgnoreCase) ||
            exeFileName.Equals("xvsrdwow64.exe", StringComparison.OrdinalIgnoreCase);

        if (!isSenseReader)
            return false;

        return width >= monitorWidth * 0.85 && height >= monitorHeight * 0.85;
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

    private static (int Width, int Height) GetPrimaryScreenSize()
    {
        int w = GetSystemMetrics(SM_CXSCREEN);
        int h = GetSystemMetrics(SM_CYSCREEN);
        if (w <= 0) w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        if (h <= 0) h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return (w, h);
    }

    public ScreenCurtainInfo? DetectScreenCurtain()
    {
        var (monW, monH) = GetPrimaryScreenSize();
        ScreenCurtainInfo? found = null;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsWindowCloaked(hwnd))
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            var (exePath, _, _) = GetProcessMetadata((int)pid);
            string exeName = string.IsNullOrEmpty(exePath) ? "" : Path.GetFileName(exePath);
            if (!exeName.Equals("xvsrd.exe", StringComparison.OrdinalIgnoreCase) &&
                !exeName.Equals("xvsrdwow64.exe", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var bounds = GetVisibleBounds(hwnd);
            bool clickThrough = IsClickThroughOverlay(hwnd);
            if (IsScreenCurtainCandidate(exeName, bounds.Width, bounds.Height, monW, monH, clickThrough))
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

        return found;
    }

    private bool IsMatchForTarget(IntPtr root, IntPtr targetHwnd)
    {
        if (root == targetHwnd) return true;
        if (NativeMethods.GetWindow(root, GW_OWNER) == targetHwnd) return true;

        GetWindowThreadProcessId(targetHwnd, out uint targetPid);
        GetWindowThreadProcessId(root, out uint hitPid);
        if (targetPid != 0 && targetPid == hitPid)
        {
            string cls = GetWindowClassName(root);
            if (PopupClasses.Contains(cls) || NativeMethods.GetWindow(root, GW_OWNER) != IntPtr.Zero)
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

        if (IsMatchForTarget(root, targetHwnd))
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
        if (IsClickThroughOverlay(root))
        {
            IntPtr resolved = IntPtr.Zero;
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsWindowCloaked(hwnd))
                    return true;
                string cls = GetWindowClassName(hwnd);
                if (IgnoredShellClasses.Contains(cls))
                    return true;
                if (IsClickThroughOverlay(hwnd))
                    return true;

                var b = GetVisibleBounds(hwnd);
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
                if (IsMatchForTarget(root, targetHwnd))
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
        var bounds = GetVisibleBounds(root);
        var (monW, monH) = GetPrimaryScreenSize();
        bool isCurtain = IsScreenCurtainCandidate(exeName, bounds.Width, bounds.Height, monW, monH, clickThrough);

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

                // Try to match an existing running app by AUMID or exe path or display name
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

    public (bool Launched, string LaunchMethod, List<WindowInfo> Windows) LaunchApp(string appId, string? arguments = null, int waitMs = 3000)
    {
        if (string.IsNullOrWhiteSpace(appId))
            throw new ArgumentException("app is required.");

        var beforeIds = new HashSet<long>(ListWindows().Select(w => w.Id));
        string method;
        int? launchedPid = null;

        if (File.Exists(appId) || appId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            method = "process_start";
            var psi = new ProcessStartInfo
            {
                FileName = appId,
                Arguments = arguments ?? "",
                UseShellExecute = true
            };
            using var proc = Process.Start(psi);
            if (proc != null)
            {
                try { launchedPid = proc.Id; } catch { }
            }
        }
        else
        {
            method = "apps_folder";
            var psi = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"shell:AppsFolder\\{appId}",
                UseShellExecute = true
            };
            using var _ = Process.Start(psi);
        }

        var foundWindows = new List<WindowInfo>();
        var sw = Stopwatch.StartNew();
        int cap = Math.Clamp(waitMs, 200, 15000);
        while (sw.ElapsedMilliseconds < cap)
        {
            Thread.Sleep(250);
            var current = ListWindows();
            var newlyOpened = current.Where(w => !beforeIds.Contains(w.Id)).ToList();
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

        // If the app was single-instance and focused an existing window, return matching windows
        if (foundWindows.Count == 0)
        {
            var current = ListWindows();
            string token = Path.GetFileNameWithoutExtension(appId);
            foundWindows = current.Where(w =>
                w.App.Equals(appId, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(token) && (w.App.Contains(token, StringComparison.OrdinalIgnoreCase) ||
                                                  w.DisplayName.Contains(token, StringComparison.OrdinalIgnoreCase))))
                .ToList();
        }

        return (true, method, foundWindows);
    }
}
