using System.Runtime.InteropServices;

namespace ComputerUseServer;

/// <summary>
/// Scoped low-level physical keyboard emergency stop monitor (WH_KEYBOARD_LL).
/// Active ONLY while a mutating automation tool or computer_js cell is executing.
/// Strictly ignores injected SendInput keys (LLKHF_INJECTED / LLKHF_LOWER_IL_INJECTED)
/// so automated Esc/game presses never false-trigger cancellation, and creates no visual
/// overlay windows so Sense Reader / NVDA focus and Screen Curtain are never disturbed.
/// </summary>
public sealed class EmergencyStopMonitor : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int HC_ACTION = 0;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint WM_QUIT = 0x0012;
    private const uint WM_APP_INSTALL = 0x8001;
    private const uint WM_APP_UNINSTALL = 0x8002;
    private const uint LLKHF_LOWER_IL_INJECTED = 0x00000002;
    private const uint LLKHF_INJECTED = 0x00000010;

    private const uint VK_ESCAPE = 0x1B;
    private const uint VK_PAUSE = 0x13;
    private const uint VK_SCROLL = 0x91;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public NativeMethods.POINT pt;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessageW(uint idThread, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    private readonly Action<string> _onTriggered;
    private readonly uint _triggerVk;
    private readonly string _triggerKeyName;
    private readonly object _lifecycleLock = new();
    private Thread? _pumpThread;
    private uint _pumpThreadId;
    private ManualResetEventSlim? _pumpReady;
    private LowLevelKeyboardProc? _hookDelegate;
    private IntPtr _hookHandle;
    private int _activeScopes;
    private int _disposed;
    private int _suppressNextKeyUp;
    private long _lastTriggerTicks;

    public bool IsEnabled => _triggerVk != 0;
    public string TriggerKeyName => _triggerKeyName;

    public EmergencyStopMonitor(Action<string> onTriggered, string? configuredKey = null)
    {
        _onTriggered = onTriggered ?? throw new ArgumentNullException(nameof(onTriggered));
        string raw = configuredKey ?? Environment.GetEnvironmentVariable("COMPUTER_USE_EMERGENCY_STOP_KEY") ?? "esc";
        (_triggerVk, _triggerKeyName) = ParseConfiguredKey(raw);
    }

    internal static (uint Vk, string KeyName) ParseConfiguredKey(string? raw)
    {
        string norm = (raw ?? "esc").Trim().ToLowerInvariant();
        return norm switch
        {
            "" or "esc" or "escape" => (VK_ESCAPE, "Esc"),
            "pause" or "break" => (VK_PAUSE, "Pause"),
            "scroll" or "scrolllock" or "scroll_lock" => (VK_SCROLL, "ScrollLock"),
            "off" or "none" or "disabled" or "0" or "false" => (0u, "off"),
            _ => (VK_ESCAPE, "Esc")
        };
    }

    public IDisposable EnterActiveScope()
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0)
            return NoopScope.Instance;

        int count = Interlocked.Increment(ref _activeScopes);
        if (count == 1)
        {
            EnsurePumpStarted();
            uint tid = Volatile.Read(ref _pumpThreadId);
            if (tid != 0)
                PostThreadMessageW(tid, WM_APP_INSTALL, UIntPtr.Zero, IntPtr.Zero);
        }

        return new ActiveScope(this);
    }

    private void ExitActiveScope()
    {
        int count = Interlocked.Decrement(ref _activeScopes);
        if (count == 0)
        {
            uint tid = Volatile.Read(ref _pumpThreadId);
            if (tid != 0)
                PostThreadMessageW(tid, WM_APP_UNINSTALL, UIntPtr.Zero, IntPtr.Zero);
        }
        else if (count < 0)
        {
            Interlocked.CompareExchange(ref _activeScopes, 0, count);
        }
    }

    internal void TriggerForTest()
    {
        if (!IsEnabled) return;
        _onTriggered(_triggerKeyName);
    }

    private void EnsurePumpStarted()
    {
        lock (_lifecycleLock)
        {
            if (_disposed != 0 || _pumpThread != null)
                return;

            var ready = new ManualResetEventSlim(false);
            _pumpReady = ready;
            var t = new Thread(() => RunPump(ready))
            {
                IsBackground = true,
                Name = "ComputerUse-EmergencyStopHook"
            };
            _pumpThread = t;
            t.Start();
            ready.Wait(TimeSpan.FromSeconds(2));
        }
    }

    private void RunPump(ManualResetEventSlim ready)
    {
        try
        {
            // Force creation of this thread's Win32 message queue before signalling ready.
            PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);
            Volatile.Write(ref _pumpThreadId, NativeMethods.GetCurrentThreadId());
            _hookDelegate = HookCallback;
            ready.Set();

            while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_APP_INSTALL)
                {
                    if (_hookHandle == IntPtr.Zero && Volatile.Read(ref _activeScopes) > 0 && Volatile.Read(ref _disposed) == 0)
                    {
                        _hookHandle = SetWindowsHookExW(WH_KEYBOARD_LL, _hookDelegate, GetModuleHandleW(null), 0);
                    }
                    continue;
                }

                if (msg.message == WM_APP_UNINSTALL)
                {
                    if (_hookHandle != IntPtr.Zero && Volatile.Read(ref _activeScopes) <= 0)
                    {
                        UnhookWindowsHookEx(_hookHandle);
                        _hookHandle = IntPtr.Zero;
                    }
                    continue;
                }

                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch
        {
            // Best-effort emergency stop hook; never crash server if hook is unavailable in headless session.
            try { ready.Set(); } catch { }
        }
        finally
        {
            if (_hookHandle != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hookHandle); } catch { }
                _hookHandle = IntPtr.Zero;
            }
            Volatile.Write(ref _pumpThreadId, 0);
        }
    }

    private static bool HasAnyPhysicalModifierPressed() =>
        (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 ||
        (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0 ||
        (GetAsyncKeyState(VK_MENU) & 0x8000) != 0 ||
        (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 ||
        (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == HC_ACTION)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_KEYUP || msg == WM_SYSKEYUP)
            {
                if (Volatile.Read(ref _suppressNextKeyUp) != 0)
                {
                    var upInfo = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    bool isInjectedUp = (upInfo.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0;
                    if (!isInjectedUp && upInfo.vkCode == _triggerVk &&
                        Interlocked.Exchange(ref _suppressNextKeyUp, 0) == 1)
                    {
                        return new IntPtr(1);
                    }
                }
            }
            else if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && Volatile.Read(ref _activeScopes) > 0)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                bool isInjected = (info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0;
                if (!isInjected && info.vkCode == _triggerVk && !HasAnyPhysicalModifierPressed())
                {
                    Interlocked.Exchange(ref _suppressNextKeyUp, 1);
                    long now = Environment.TickCount64;
                    long prev = Interlocked.Exchange(ref _lastTriggerTicks, now);
                    if (now - prev >= 120)
                    {
                        string keyName = _triggerKeyName;
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try { _onTriggered(keyName); } catch { }
                        });
                    }
                    // Swallow the trigger key without forwarding to CallNextHookEx so target apps never see a spurious Esc.
                    return new IntPtr(1);
                }
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Thread? t;
        ManualResetEventSlim? ready;
        uint tid;
        lock (_lifecycleLock)
        {
            tid = Volatile.Read(ref _pumpThreadId);
            if (tid != 0)
            {
                try { PostThreadMessageW(tid, WM_QUIT, UIntPtr.Zero, IntPtr.Zero); } catch { }
            }
            t = _pumpThread;
            _pumpThread = null;
            ready = _pumpReady;
            _pumpReady = null;
        }

        if (t != null && t.IsAlive)
        {
            try { t.Join(TimeSpan.FromMilliseconds(500)); } catch { }
        }
        ready?.Dispose();
    }

    private sealed class ActiveScope : IDisposable
    {
        private EmergencyStopMonitor? _owner;
        public ActiveScope(EmergencyStopMonitor owner) => _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ExitActiveScope();
    }

    private sealed class NoopScope : IDisposable
    {
        public static readonly NoopScope Instance = new();
        public void Dispose() { }
    }
}
