using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer;

public sealed class ImeStateInfo
{
    [JsonPropertyName("available")] public bool Available { get; set; }
    [JsonPropertyName("isOpen")] public bool IsOpen { get; set; }
    [JsonPropertyName("conversionMode")] public int ConversionMode { get; set; }
    [JsonPropertyName("mode")] public string Mode { get; set; } = "unknown";
    [JsonPropertyName("keyboardLayout")] public string? KeyboardLayout { get; set; }
}

public sealed class InputEngine : IDisposable
{
    private static readonly int InputSize = Marshal.SizeOf<INPUT>();
    internal const long MaxClipboardTotalBackupBytes = 16L * 1024 * 1024;
    private const int DefaultClickHoldMs = 15;
    private const uint ImeCmodeNative = 0x0001;

    // Non-HGLOBAL GDI / owner-display clipboard formats that cannot be safely copied via GlobalLock/GlobalSize.
    private static readonly HashSet<uint> NonHGlobalClipboardFormats = new()
    {
        2,    // CF_BITMAP
        3,    // CF_METAFILEPICT
        9,    // CF_PALETTE
        14,   // CF_ENHMETAFILE
        0x80, // CF_OWNERDISPLAY
        0x81, // CF_DSPTEXT
        0x82, // CF_DSPBITMAP
        0x83, // CF_DSPMETAFILEPICT
        0x8E  // CF_DSPENHMETAFILE
    };

    private static readonly string[] UnsafeOleClipboardFormatNames =
    {
        "DataObject",
        "Ole Private Data",
        "Object Descriptor",
        "Link Source",
        "Link Source Descriptor",
        "Embed Source",
        "Embedded Object",
        "Native",
        "OwnerLink",
        "ObjectLink"
    };

    private static readonly Lazy<uint> FmtExcludeFromMonitor = new(() =>
        RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing"));

    private static readonly Lazy<uint> FmtCanIncludeInHistory = new(() =>
        RegisterClipboardFormatW("CanIncludeInClipboardHistory"));

    private static readonly Lazy<uint> FmtCanUploadToCloud = new(() =>
        RegisterClipboardFormatW("CanUploadToCloudClipboard"));

    private static readonly Lazy<HashSet<uint>> UnsafeRegisteredClipboardFormats = new(() =>
    {
        var set = new HashSet<uint>();
        foreach (string name in UnsafeOleClipboardFormatNames)
        {
            uint fmt = RegisterClipboardFormatW(name);
            if (fmt != 0)
                set.Add(fmt);
        }
        return set;
    });

    internal Func<INPUT[], uint>? SendInputOverride { get; set; }

    private readonly record struct HeldKeyEntry(ushort Vk, ushort Scan, bool Extended, bool UseScanCode);

    private readonly object _heldLock = new();
    private readonly HashSet<HeldKeyEntry> _heldKeys = new();
    private readonly HashSet<uint> _heldMouseUpFlags = new();
    private readonly EventHandler _processExitHandler;
    private int _disposed;

    // Extended virtual keys requiring KEYEVENTF_EXTENDEDKEY
    private static readonly HashSet<ushort> ExtendedKeys = new()
    {
        0x15, // VK_HANGUL (Right Alt / E0 38)
        0x19, // VK_HANJA  (Right Ctrl / E0 1D)
        0x21, // VK_PRIOR (PageUp)
        0x22, // VK_NEXT (PageDown)
        0x23, // VK_END
        0x24, // VK_HOME
        0x25, // VK_LEFT
        0x26, // VK_UP
        0x27, // VK_RIGHT
        0x28, // VK_DOWN
        0x2C, // VK_SNAPSHOT (PrintScreen)
        0x2D, // VK_INSERT
        0x2E, // VK_DELETE
        0x5B, // VK_LWIN
        0x5C, // VK_RWIN
        0x5D, // VK_APPS
        0xA3, // VK_RCONTROL
        0xA5, // VK_RMENU
        0x6F, // VK_DIVIDE
        0x90  // VK_NUMLOCK
    };

    // Explicit hardware scan codes for keys where MapVirtualKeyExW returns 0 or omits E0 extended prefix.
    private static readonly Dictionary<ushort, (ushort Scan, bool Extended)> ExplicitScanCodes = new()
    {
        [0x15] = (0x38, true),  // VK_HANGUL (Korean Right Alt / E0 38)
        [0x19] = (0x1D, true),  // VK_HANJA  (Korean Right Ctrl / E0 1D)
        [0xA3] = (0x1D, true),  // VK_RCONTROL (E0 1D)
        [0xA5] = (0x38, true),  // VK_RMENU    (E0 38)
        [0x13] = (0x45, false), // VK_PAUSE
        [0x2C] = (0x37, true),  // VK_SNAPSHOT (PrintScreen)
        [0xA0] = (0x2A, false), // VK_LSHIFT
        [0xA1] = (0x36, false), // VK_RSHIFT
        [0xA2] = (0x1D, false), // VK_LCONTROL
        [0xA4] = (0x38, false), // VK_LMENU
        [0x5B] = (0x5B, true),  // VK_LWIN
        [0x5C] = (0x5C, true),  // VK_RWIN
        [0x5D] = (0x5D, true)   // VK_APPS
    };

    // Valid modifier virtual keys allowed in Click(..., modifiers)
    private static readonly HashSet<ushort> ModifierVirtualKeys = new()
    {
        0x10, 0x11, 0x12, // VK_SHIFT, VK_CONTROL, VK_MENU
        0xA0, 0xA1,       // VK_LSHIFT, VK_RSHIFT
        0xA2, 0xA3,       // VK_LCONTROL, VK_RCONTROL
        0xA4, 0xA5,       // VK_LMENU, VK_RMENU
        0x5B, 0x5C        // VK_LWIN, VK_RWIN
    };

    // Supports both standard hotkey names and X Window System keysym-style names (ChatGPT sky convention)
    private static readonly Dictionary<string, (ushort Vk, bool Extended, bool ImpliesShift)> KeyMap =
        new(StringComparer.OrdinalIgnoreCase)
        {
            // Modifiers
            ["ctrl"] = (0xA2, false, false),
            ["control"] = (0xA2, false, false),
            ["control_l"] = (0xA2, false, false),
            ["lctrl"] = (0xA2, false, false),
            ["control_r"] = (0xA3, true, false),
            ["rctrl"] = (0xA3, true, false),
            ["shift"] = (0xA0, false, false),
            ["shift_l"] = (0xA0, false, false),
            ["lshift"] = (0xA0, false, false),
            ["shift_r"] = (0xA1, false, false),
            ["rshift"] = (0xA1, false, false),
            ["alt"] = (0xA4, false, false),
            ["alt_l"] = (0xA4, false, false),
            ["lalt"] = (0xA4, false, false),
            ["alt_r"] = (0xA5, true, false),
            ["ralt"] = (0xA5, true, false),
            ["win"] = (0x5B, true, false),
            ["windows"] = (0x5B, true, false),
            ["meta"] = (0x5B, true, false),
            ["super"] = (0x5B, true, false),
            ["super_l"] = (0x5B, true, false),
            ["super_r"] = (0x5C, true, false),
            ["cmd"] = (0x5B, true, false),
            ["command"] = (0x5B, true, false),

            // Navigation & editing
            ["enter"] = (0x0D, false, false),
            ["return"] = (0x0D, false, false),
            ["tab"] = (0x09, false, false),
            ["iso_left_tab"] = (0x09, false, true),
            ["space"] = (0x20, false, false),
            ["backspace"] = (0x08, false, false),
            ["bs"] = (0x08, false, false),
            ["esc"] = (0x1B, false, false),
            ["escape"] = (0x1B, false, false),
            ["delete"] = (0x2E, true, false),
            ["del"] = (0x2E, true, false),
            ["insert"] = (0x2D, true, false),
            ["ins"] = (0x2D, true, false),
            ["home"] = (0x24, true, false),
            ["end"] = (0x23, true, false),
            ["pageup"] = (0x21, true, false),
            ["page_up"] = (0x21, true, false),
            ["pgup"] = (0x21, true, false),
            ["prior"] = (0x21, true, false),
            ["pagedown"] = (0x22, true, false),
            ["page_down"] = (0x22, true, false),
            ["pgdn"] = (0x22, true, false),
            ["next"] = (0x22, true, false),
            ["up"] = (0x26, true, false),
            ["down"] = (0x28, true, false),
            ["left"] = (0x25, true, false),
            ["right"] = (0x27, true, false),
            ["capslock"] = (0x14, false, false),
            ["caps_lock"] = (0x14, false, false),
            ["numlock"] = (0x90, true, false),
            ["num_lock"] = (0x90, true, false),
            ["scrolllock"] = (0x91, false, false),
            ["printscreen"] = (0x2C, true, false),
            ["print"] = (0x2C, true, false),
            ["snapshot"] = (0x2C, true, false),
            ["pause"] = (0x13, false, false),
            ["menu"] = (0x5D, true, false),
            ["apps"] = (0x5D, true, false),
            ["hangul"] = (0x15, true, false),
            ["kana"] = (0x15, true, false),
            ["hanja"] = (0x19, true, false),

            // Numpad (X11 KP_* & Numpad_* aliases)
            ["kp_0"] = (0x60, false, false), ["numpad_0"] = (0x60, false, false), ["num0"] = (0x60, false, false),
            ["kp_1"] = (0x61, false, false), ["numpad_1"] = (0x61, false, false), ["num1"] = (0x61, false, false),
            ["kp_2"] = (0x62, false, false), ["numpad_2"] = (0x62, false, false), ["num2"] = (0x62, false, false),
            ["kp_3"] = (0x63, false, false), ["numpad_3"] = (0x63, false, false), ["num3"] = (0x63, false, false),
            ["kp_4"] = (0x64, false, false), ["numpad_4"] = (0x64, false, false), ["num4"] = (0x64, false, false),
            ["kp_5"] = (0x65, false, false), ["numpad_5"] = (0x65, false, false), ["num5"] = (0x65, false, false),
            ["kp_6"] = (0x66, false, false), ["numpad_6"] = (0x66, false, false), ["num6"] = (0x66, false, false),
            ["kp_7"] = (0x67, false, false), ["numpad_7"] = (0x67, false, false), ["num7"] = (0x67, false, false),
            ["kp_8"] = (0x68, false, false), ["numpad_8"] = (0x68, false, false), ["num8"] = (0x68, false, false),
            ["kp_9"] = (0x69, false, false), ["numpad_9"] = (0x69, false, false), ["num9"] = (0x69, false, false),
            ["kp_multiply"] = (0x6A, false, false), ["numpad_multiply"] = (0x6A, false, false),
            ["kp_add"] = (0x6B, false, false), ["numpad_add"] = (0x6B, false, false),
            ["kp_subtract"] = (0x6D, false, false), ["numpad_subtract"] = (0x6D, false, false),
            ["kp_decimal"] = (0x6E, false, false), ["numpad_decimal"] = (0x6E, false, false),
            ["kp_divide"] = (0x6F, true, false), ["numpad_divide"] = (0x6F, true, false),
            ["kp_enter"] = (0x0D, true, false), ["numpad_enter"] = (0x0D, true, false),

            // Punctuation & X11 keysyms
            ["period"] = (0xBE, false, false), ["."] = (0xBE, false, false),
            ["greater"] = (0xBE, false, true), [">"] = (0xBE, false, true),
            ["comma"] = (0xBC, false, false), [","] = (0xBC, false, false),
            ["less"] = (0xBC, false, true), ["<"] = (0xBC, false, true),
            ["slash"] = (0xBF, false, false), ["/"] = (0xBF, false, false),
            ["question"] = (0xBF, false, true), ["?"] = (0xBF, false, true),
            ["semicolon"] = (0xBA, false, false), [";"] = (0xBA, false, false),
            ["colon"] = (0xBA, false, true), [":"] = (0xBA, false, true),
            ["minus"] = (0xBD, false, false), ["-"] = (0xBD, false, false),
            ["underscore"] = (0xBD, false, true), ["_"] = (0xBD, false, true),
            ["equal"] = (0xBB, false, false), ["="] = (0xBB, false, false),
            ["plus"] = (0xBB, false, true), ["+"] = (0xBB, false, true),
            ["bracketleft"] = (0xDB, false, false), ["["] = (0xDB, false, false),
            ["braceleft"] = (0xDB, false, true), ["{"] = (0xDB, false, true),
            ["backslash"] = (0xDC, false, false), ["\\"] = (0xDC, false, false),
            ["bar"] = (0xDC, false, true), ["|"] = (0xDC, false, true),
            ["bracketright"] = (0xDD, false, false), ["]"] = (0xDD, false, false),
            ["braceright"] = (0xDD, false, true), ["}"] = (0xDD, false, true),
            ["apostrophe"] = (0xDE, false, false), ["'"] = (0xDE, false, false),
            ["quotedbl"] = (0xDE, false, true), ["\""] = (0xDE, false, true),
            ["grave"] = (0xC0, false, false), ["`"] = (0xC0, false, false),
            ["asciitilde"] = (0xC0, false, true), ["~"] = (0xC0, false, true),

            // Media keys
            ["volumemute"] = (0xAD, true, false), ["volumedown"] = (0xAE, true, false), ["volumeup"] = (0xAF, true, false),
            ["mediaplaypause"] = (0xB3, true, false), ["medianext"] = (0xB0, true, false), ["mediaprev"] = (0xB1, true, false),
        };

    static InputEngine()
    {
        for (int f = 1; f <= 24; f++)
            KeyMap[$"f{f}"] = ((ushort)(0x70 + f - 1), false, false);
    }

    public InputEngine()
    {
        _processExitHandler = (_, _) =>
        {
            try { ReleaseAllHeldInputs(releaseCommonModifiers: false); } catch { }
        };
        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
        try { ReleaseAllHeldInputs(releaseCommonModifiers: false); } catch { }
    }

    internal int HeldKeyCount
    {
        get { lock (_heldLock) return _heldKeys.Count; }
    }

    internal int HeldMouseButtonCount
    {
        get { lock (_heldLock) return _heldMouseUpFlags.Count; }
    }

    private void TrackHeldKey(HeldKeyEntry entry)
    {
        lock (_heldLock) _heldKeys.Add(entry);
    }

    private void UntrackHeldKey(HeldKeyEntry entry)
    {
        lock (_heldLock) _heldKeys.Remove(entry);
    }

    private void TrackHeldMouseUp(uint upFlag)
    {
        lock (_heldLock) _heldMouseUpFlags.Add(upFlag);
    }

    private void UntrackHeldMouseUp(uint upFlag)
    {
        lock (_heldLock) _heldMouseUpFlags.Remove(upFlag);
    }

    private void SendInputsBestEffort(INPUT[] inputs)
    {
        if (inputs.Length == 0) return;
        try
        {
            if (SendInputOverride != null)
                SendInputOverride(inputs);
            else
                SendInput((uint)inputs.Length, inputs, InputSize);
        }
        catch { }
    }

    /// <summary>
    /// Releases all currently tracked held keys and mouse buttons (and optionally standard Ctrl/Shift/Alt modifiers).
    /// Safe to call from ProcessExit, Dispose, emergency error handlers, or the computer_release_all_inputs MCP tool.
    /// </summary>
    public (int KeysReleased, int MouseButtonsReleased) ReleaseAllHeldInputs(bool releaseCommonModifiers = false)
    {
        List<HeldKeyEntry> keys;
        List<uint> mouseUps;

        lock (_heldLock)
        {
            keys = _heldKeys.ToList();
            mouseUps = _heldMouseUpFlags.ToList();
            _heldKeys.Clear();
            _heldMouseUpFlags.Clear();
        }

        var releaseBatch = new List<INPUT>(keys.Count + mouseUps.Count + 6);
        int keysReleased = 0;
        int mouseReleased = 0;

        foreach (uint upFlag in mouseUps)
        {
            releaseBatch.Add(new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT { dwFlags = upFlag }
                }
            });
            mouseReleased++;
        }

        var releasedVks = new HashSet<ushort>();
        foreach (var k in keys)
        {
            uint flags = KEYEVENTF_KEYUP;
            if (k.Extended) flags |= KEYEVENTF_EXTENDEDKEY;
            ushort outVk = k.Vk;
            if (k.UseScanCode && k.Scan != 0)
            {
                flags |= KEYEVENTF_SCANCODE;
                outVk = 0;
            }
            releaseBatch.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = outVk, wScan = k.Scan, dwFlags = flags }
                }
            });
            if (k.Vk != 0) releasedVks.Add(k.Vk);
            keysReleased++;
        }

        if (releaseCommonModifiers)
        {
            // Release Left/Right Ctrl, Shift, Alt (avoid unprompted LWin up unless tracked, as standalone Win key events can open Start).
            (ushort Vk, ushort Scan, bool Ext)[] commonMods =
            {
                (0xA2, 0x1D, false), // LCTRL
                (0xA3, 0x1D, true),  // RCTRL
                (0xA0, 0x2A, false), // LSHIFT
                (0xA1, 0x36, false), // RSHIFT
                (0xA4, 0x38, false), // LALT
                (0xA5, 0x38, true)   // RALT
            };
            foreach (var (vk, scan, ext) in commonMods)
            {
                if (releasedVks.Contains(vk)) continue;
                uint flags = KEYEVENTF_KEYUP | (ext ? KEYEVENTF_EXTENDEDKEY : 0u);
                releaseBatch.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags }
                    }
                });
                keysReleased++;
            }
        }

        if (releaseBatch.Count > 0)
            SendInputsBestEffort(releaseBatch.ToArray());

        return (keysReleased, mouseReleased);
    }

    private void SendInputsOrThrow(INPUT[] inputs, string action)
    {
        if (inputs.Length == 0) return;
        uint sent = SendInputOverride != null
            ? SendInputOverride(inputs)
            : SendInput((uint)inputs.Length, inputs, InputSize);

        if (sent != (uint)inputs.Length)
        {
            int err = Marshal.GetLastWin32Error();

            // On partial drop, emergency-release any DOWN events that were inserted into the OS queue
            // plus any tracked held inputs so keys/mouse buttons never stay stuck down.
            if (sent > 0)
            {
                EmergencyReleasePartialBatch(inputs, (int)Math.Min(sent, (uint)inputs.Length));
                ReleaseAllHeldInputs(releaseCommonModifiers: false);
            }

            string detail = sent == 0
                ? $"sent 0 of {inputs.Length} events"
                : $"partial SendInput drop (sent {sent} of {inputs.Length} events; emergency release attempted)";

            throw new InvalidOperationException(
                $"Win32 SendInput failed during {action}: {detail} (err={err}). " +
                "Input may be blocked by Windows UIPI/elevation (target window running as Administrator) or a secure/locked desktop.");
        }
    }

    private void EmergencyReleasePartialBatch(INPUT[] inputs, int sentCount)
    {
        var unmatchedKeys = new List<KEYBDINPUT>();
        var unmatchedMouseUps = new HashSet<uint>();

        for (int i = 0; i < sentCount; i++)
        {
            var inp = inputs[i];
            if (inp.type == INPUT_KEYBOARD)
            {
                var ki = inp.U.ki;
                bool isUp = (ki.dwFlags & KEYEVENTF_KEYUP) != 0;
                if (!isUp)
                {
                    unmatchedKeys.Add(ki);
                }
                else
                {
                    int matchIdx = unmatchedKeys.FindLastIndex(k =>
                        k.wVk == ki.wVk && k.wScan == ki.wScan &&
                        (k.dwFlags & KEYEVENTF_UNICODE) == (ki.dwFlags & KEYEVENTF_UNICODE));
                    if (matchIdx >= 0)
                        unmatchedKeys.RemoveAt(matchIdx);
                }
            }
            else if (inp.type == INPUT_MOUSE)
            {
                uint f = inp.U.mi.dwFlags;
                if ((f & MOUSEEVENTF_LEFTDOWN) != 0) unmatchedMouseUps.Add(MOUSEEVENTF_LEFTUP);
                if ((f & MOUSEEVENTF_LEFTUP) != 0) unmatchedMouseUps.Remove(MOUSEEVENTF_LEFTUP);
                if ((f & MOUSEEVENTF_RIGHTDOWN) != 0) unmatchedMouseUps.Add(MOUSEEVENTF_RIGHTUP);
                if ((f & MOUSEEVENTF_RIGHTUP) != 0) unmatchedMouseUps.Remove(MOUSEEVENTF_RIGHTUP);
                if ((f & MOUSEEVENTF_MIDDLEDOWN) != 0) unmatchedMouseUps.Add(MOUSEEVENTF_MIDDLEUP);
                if ((f & MOUSEEVENTF_MIDDLEUP) != 0) unmatchedMouseUps.Remove(MOUSEEVENTF_MIDDLEUP);
            }
        }

        var cleanup = new List<INPUT>(unmatchedKeys.Count + unmatchedMouseUps.Count);
        foreach (uint upFlag in unmatchedMouseUps)
        {
            cleanup.Add(new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion { mi = new MOUSEINPUT { dwFlags = upFlag } }
            });
        }
        for (int i = unmatchedKeys.Count - 1; i >= 0; i--)
        {
            var ki = unmatchedKeys[i];
            ki.dwFlags |= KEYEVENTF_KEYUP;
            cleanup.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion { ki = ki }
            });
        }

        if (cleanup.Count > 0)
            SendInputsBestEffort(cleanup.ToArray());
    }

    private static void SleepCancellable(int ms, CancellationToken ct)
    {
        if (ms <= 0)
        {
            ct.ThrowIfCancellationRequested();
            return;
        }
        if (ct.CanBeCanceled)
        {
            if (ct.WaitHandle.WaitOne(ms))
                ct.ThrowIfCancellationRequested();
        }
        else
        {
            Thread.Sleep(ms);
        }
    }

    internal static (int NormX, int NormY) ToVirtualDesktopAbsoluteForRect(
        int screenX,
        int screenY,
        int vLeft,
        int vTop,
        int vWidth,
        int vHeight)
    {
        int w = Math.Max(1, vWidth);
        int h = Math.Max(1, vHeight);

        // Pixel-center 65536 mapping guarantees zero off-by-1 drift under Windows' floor((nx * vW) / 65536) decoder.
        int nx = (int)Math.Floor(((screenX - vLeft + 0.5) * 65536.0) / w);
        int ny = (int)Math.Floor(((screenY - vTop + 0.5) * 65536.0) / h);
        return (Math.Clamp(nx, 0, 65535), Math.Clamp(ny, 0, 65535));
    }

    private static (int NormX, int NormY) ToVirtualDesktopAbsolute(int screenX, int screenY)
    {
        int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vW = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vH = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        return ToVirtualDesktopAbsoluteForRect(screenX, screenY, vLeft, vTop, vW, vH);
    }

    public void MoveMouse(int screenX, int screenY)
    {
        var (nx, ny) = ToVirtualDesktopAbsolute(screenX, screenY);
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT
                    {
                        dx = nx,
                        dy = ny,
                        dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                    }
                }
            }
        };
        SendInputsOrThrow(inputs, "mouse_move");
    }

    public void Click(
        int screenX,
        int screenY,
        string button = "left",
        int clickCount = 1,
        IReadOnlyList<string>? modifiers = null,
        CancellationToken ct = default,
        int holdMs = DefaultClickHoldMs)
    {
        ct.ThrowIfCancellationRequested();
        var (downFlag, upFlag) = ResolveMouseButton(button);
        int count = Math.Clamp(clickCount, 1, 3);
        int clickHold = Math.Clamp(holdMs, 0, 500);

        var modKeys = new List<(ushort Vk, bool Ext)>();
        if (modifiers != null)
        {
            foreach (var rawMod in modifiers)
            {
                if (string.IsNullOrWhiteSpace(rawMod))
                    throw new ArgumentException("Click modifier cannot be empty.");

                if (!TryResolveKey(rawMod, out ushort vk, out bool ext, out _) || !ModifierVirtualKeys.Contains(vk))
                {
                    throw new ArgumentException(
                        $"Unknown or invalid click modifier '{rawMod}'. Supported modifiers: ctrl, shift, alt, win (and left/right variants).");
                }
                modKeys.Add((vk, ext));
            }
        }

        var pressedMods = new List<HeldKeyEntry>();
        try
        {
            foreach (var (vk, ext) in modKeys)
            {
                ct.ThrowIfCancellationRequested();
                var held = SendKeyEvent(vk, ext, keyUp: false);
                pressedMods.Add(held);
            }

            MoveMouse(screenX, screenY);
            SleepCancellable(25, ct);

            var (nx, ny) = ToVirtualDesktopAbsolute(screenX, screenY);
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                SendMouseEvent(nx, ny, downFlag | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, "mouse_click_down");
                TrackHeldMouseUp(upFlag);
                try
                {
                    if (clickHold > 0)
                        SleepCancellable(clickHold, ct);
                }
                finally
                {
                    try
                    {
                        SendMouseEvent(nx, ny, upFlag | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, "mouse_click_up");
                    }
                    finally
                    {
                        UntrackHeldMouseUp(upFlag);
                    }
                }

                if (i + 1 < count) SleepCancellable(55, ct);
            }
        }
        finally
        {
            for (int i = pressedMods.Count - 1; i >= 0; i--)
            {
                var held = pressedMods[i];
                try { ReleaseHeldKey(held); }
                catch { UntrackHeldKey(held); }
            }
        }
    }

    public void Drag(int fromX, int fromY, int toX, int toY, string button = "left", int durationMs = 280, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (downFlag, upFlag) = ResolveMouseButton(button);
        int dur = Math.Clamp(durationMs, 40, 5000);
        int steps = Math.Clamp(dur / 16, 6, 60);

        MoveMouse(fromX, fromY);
        SleepCancellable(30, ct);

        var (fnx, fny) = ToVirtualDesktopAbsolute(fromX, fromY);
        SendMouseEvent(fnx, fny, downFlag | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, "mouse_drag_down");
        TrackHeldMouseUp(upFlag);

        try
        {
            SleepCancellable(35, ct);
            int sleepStep = Math.Max(5, dur / steps);
            for (int i = 1; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();
                double t = i / (double)steps;
                int cx = (int)Math.Round(fromX + (toX - fromX) * t);
                int cy = (int)Math.Round(fromY + (toY - fromY) * t);
                MoveMouse(cx, cy);
                SleepCancellable(sleepStep, ct);
            }
        }
        finally
        {
            try
            {
                // Release the mouse button in place so cancellation or error mid-drag never teleports and drops at destination.
                SendMouseEvent(0, 0, upFlag, "mouse_drag_up");
            }
            catch { }
            finally
            {
                UntrackHeldMouseUp(upFlag);
            }
        }
    }

    /// <summary>
    /// Scrolls at (screenX, screenY). Follows ChatGPT sky convention:
    /// scrollY > 0 scrolls DOWN, scrollY < 0 scrolls UP;
    /// scrollX > 0 scrolls RIGHT, scrollX < 0 scrolls LEFT.
    /// Delta is roughly in pixels/wheel units (120 = 1 standard mouse wheel notch).
    /// </summary>
    public void Scroll(int screenX, int screenY, int scrollX, int scrollY, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        MoveMouse(screenX, screenY);
        SleepCancellable(25, ct);

        if (scrollY != 0)
        {
            ct.ThrowIfCancellationRequested();
            // Win32 WHEEL_DELTA: positive = scroll UP, negative = scroll DOWN -> invert scrollY
            int winDeltaY = -scrollY;
            SendWheelEvent(MOUSEEVENTF_WHEEL, winDeltaY);
        }
        if (scrollX != 0)
        {
            ct.ThrowIfCancellationRequested();
            // Win32 HWHEEL: positive = scroll RIGHT, negative = scroll LEFT
            SendWheelEvent(MOUSEEVENTF_HWHEEL, scrollX);
        }
    }

    public string TypeText(
        string text,
        string method = "auto",
        bool clearFirst = false,
        bool pressEnter = false,
        bool sensitive = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (clearFirst)
        {
            PressKey("ctrl+a", ct: ct);
            SleepCancellable(40, ct);
            PressKey("backspace", ct: ct);
            SleepCancellable(40, ct);
        }

        string normMethod = (method ?? "auto").Trim().ToLowerInvariant();
        if (normMethod is not ("" or "auto" or "unicode" or "clipboard"))
            throw new ArgumentException($"Invalid typing method '{method}'. Supported: auto, unicode, clipboard.");
        bool isAuto = normMethod is "" or "auto";

        string effectiveMethod;
        if (sensitive)
        {
            // Sensitive input (passwords, tokens, OTP) MUST NEVER touch the clipboard.
            effectiveMethod = "unicode";
        }
        else
        {
            effectiveMethod = normMethod switch
            {
                "unicode" => "unicode",
                "clipboard" => "clipboard",
                _ => (text.Length > 250 || text.Count(c => c == '\n') > 5) ? "clipboard" : "unicode"
            };
        }

        string actualMethod;
        if (effectiveMethod == "clipboard")
        {
            actualMethod = TypeViaClipboardPreserve(text, allowSkipIfNonPreservable: isAuto, ct);
        }
        else
        {
            TypeViaUnicodeSendInput(text, ct);
            actualMethod = "unicode";
        }

        if (pressEnter)
        {
            SleepCancellable(35, ct);
            PressKey("enter", ct: ct);
        }

        return actualMethod;
    }

    private void TypeViaUnicodeSendInput(string text, CancellationToken ct)
    {
        string normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");
        var batch = new List<INPUT>(Math.Min(normalized.Length * 2, 128));

        void Flush()
        {
            if (batch.Count == 0) return;
            SendInputsOrThrow(batch.ToArray(), "type_unicode");
            batch.Clear();
        }

        for (int i = 0; i < normalized.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            char ch = normalized[i];

            if (ch == '\n')
            {
                Flush();
                PressKey("enter", ct: ct);
                SleepCancellable(15, ct);
                continue;
            }
            if (ch == '\t')
            {
                Flush();
                PressKey("tab", ct: ct);
                SleepCancellable(15, ct);
                continue;
            }

            // Keep UTF-16 surrogate pairs (emojis, CJK Extension B+, SMP chars) intact inside a single SendInput batch.
            if (char.IsHighSurrogate(ch) && i + 1 < normalized.Length && char.IsLowSurrogate(normalized[i + 1]))
            {
                if (batch.Count + 4 > 64)
                {
                    Flush();
                    SleepCancellable(8, ct);
                }

                char low = normalized[++i];
                batch.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE } }
                });
                batch.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
                });
                batch.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = low, dwFlags = KEYEVENTF_UNICODE } }
                });
                batch.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = low, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
                });

                if (batch.Count >= 64)
                {
                    Flush();
                    SleepCancellable(8, ct);
                }
                continue;
            }

            batch.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE }
                }
            });
            batch.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP }
                }
            });

            if (batch.Count >= 64)
            {
                Flush();
                SleepCancellable(8, ct);
            }
        }
        Flush();
    }

    private string TypeViaClipboardPreserve(string text, bool allowSkipIfNonPreservable, CancellationToken ct)
    {
        var snapshot = TrySnapshotClipboard(abortOnNonPreservable: allowSkipIfNonPreservable);

        // In "auto" mode, never clobber rich/OLE/GDI/oversized clipboard contents or an un-snapshottable clipboard:
        // fall back cleanly to Unicode SendInput instead.
        if (allowSkipIfNonPreservable && (!snapshot.Opened || snapshot.HasNonPreservableContent))
        {
            TypeViaUnicodeSendInput(text, ct);
            return "unicode";
        }

        bool wroteClipboard = false;
        try
        {
            wroteClipboard = TrySetClipboardText(text);
            if (!wroteClipboard)
            {
                TypeViaUnicodeSendInput(text, ct);
                return "unicode";
            }

            SleepCancellable(45, ct);
            PressKey("ctrl+v", ct: ct);
            int settleMs = text.Length > 2000 ? 350 : 250;
            SleepCancellable(settleMs, ct);
            return "clipboard";
        }
        finally
        {
            // Only touch clipboard in finally if TrySetClipboardText ACTUALLY wrote to it!
            if (wroteClipboard)
            {
                try
                {
                    if (snapshot.Opened && snapshot.Formats.Count > 0)
                    {
                        TryRestoreClipboard(snapshot.Formats);
                    }
                    else
                    {
                        // Clipboard was originally empty OR could not be snapshotted: clear so typed text never lingers.
                        TryEmptyClipboard();
                    }
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// Smooth relative mouse movement (MOUSEEVENTF_MOVE without ABSOLUTE).
    /// Used for 3D game camera rotation and FPS/RPG look controls.
    /// </summary>
    public void MoveMouseRelative(int dx, int dy, int steps = 12, int durationMs = 180, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int n = Math.Clamp(steps, 1, 120);
        int dur = Math.Clamp(durationMs, 0, 5000);
        int stepDelay = n > 1 && dur > 0 ? Math.Max(4, dur / n) : 0;

        double accX = 0, accY = 0;
        int sentX = 0, sentY = 0;
        double incX = dx / (double)n;
        double incY = dy / (double)n;

        for (int i = 1; i <= n; i++)
        {
            ct.ThrowIfCancellationRequested();
            accX += incX;
            accY += incY;
            int targetX = (i == n) ? dx : (int)Math.Round(accX);
            int targetY = (i == n) ? dy : (int)Math.Round(accY);
            int stepX = targetX - sentX;
            int stepY = targetY - sentY;
            sentX = targetX;
            sentY = targetY;

            if (stepX != 0 || stepY != 0)
            {
                var inputs = new[]
                {
                    new INPUT
                    {
                        type = INPUT_MOUSE,
                        U = new InputUnion
                        {
                            mi = new MOUSEINPUT
                            {
                                dx = stepX,
                                dy = stepY,
                                dwFlags = MOUSEEVENTF_MOVE
                            }
                        }
                    }
                };
                SendInputsOrThrow(inputs, "mouse_relative");
            }

            if (stepDelay > 0 && i < n)
                SleepCancellable(stepDelay, ct);
        }
    }

    internal static List<string> ParseKeyChord(string keyChord)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(keyChord))
            return tokens;

        string s = keyChord.Trim();
        int i = 0;
        bool expectToken = true;
        bool seenLiteralPlus = false;

        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;

            if (expectToken)
            {
                if (s[i] == '+')
                {
                    if (seenLiteralPlus)
                        throw new ArgumentException($"Malformed key chord '{keyChord}': duplicate literal '+' key.");
                    tokens.Add("plus");
                    seenLiteralPlus = true;
                    i++;
                    expectToken = false;
                }
                else
                {
                    int start = i;
                    while (i < s.Length && s[i] != '+') i++;
                    string tok = s[start..i].Trim();
                    if (tok.Length == 0)
                        throw new ArgumentException($"Malformed key chord '{keyChord}': empty key token.");
                    tokens.Add(tok);
                    expectToken = false;
                }
            }
            else
            {
                if (s[i] != '+')
                    throw new ArgumentException($"Malformed key chord '{keyChord}': expected '+' separator near index {i}.");
                i++;
                expectToken = true;
            }
        }

        if (expectToken)
            throw new ArgumentException($"Malformed key chord '{keyChord}': trailing '+' with no key after it.");

        return tokens;
    }

    internal static string? CheckScreenReaderKeyGuard(IReadOnlyList<(ushort Vk, bool Ext)> resolvedKeys)
    {
        if (resolvedKeys.Count < 2)
            return null;

        bool hasCtrl = resolvedKeys.Any(k => k.Vk is 0x11 or 0xA2 or 0xA3);
        bool hasAlt = resolvedKeys.Any(k => k.Vk is 0x12 or 0xA4 or 0xA5);
        bool hasBackslash = resolvedKeys.Any(k => k.Vk == 0xDC); // VK_OEM_5 ('\' / '|')
        if (hasCtrl && hasAlt && hasBackslash)
        {
            return "Blocked screen-reader/Screen Curtain shortcut (Ctrl+Alt+\\ toggles Sense Reader Screen Curtain). " +
                   "Never toggle or disable Screen Curtain without explicit user permission; pass allow_screen_reader_keys=true only when explicitly instructed by the user.";
        }

        bool hasInsert = resolvedKeys.Any(k => k.Vk == 0x2D);   // VK_INSERT (NVDA / Sense Reader modifier)
        bool hasCapsLock = resolvedKeys.Any(k => k.Vk == 0x14); // VK_CAPITAL (NVDA laptop modifier)
        bool isStandardInsertCopyPaste =
            resolvedKeys.Count == 2 &&
            resolvedKeys[1].Vk == 0x2D &&
            resolvedKeys[0].Vk is 0x11 or 0xA2 or 0xA3 or 0x10 or 0xA0 or 0xA1;
        if ((hasInsert && !isStandardInsertCopyPaste) || hasCapsLock)
        {
            string modName = hasInsert ? "Insert" : "CapsLock";
            return $"Blocked screen-reader modifier chord ({modName}+<key> is reserved for NVDA / Sense Reader commands such as Insert+Q, Insert+N, Insert+A, or NVDA+Ctrl+Esc). " +
                   "Pass allow_screen_reader_keys=true only when explicitly instructed by the user.";
        }

        return null;
    }

    public void PressKey(
        string keyChord,
        int holdMs = 0,
        bool useScanCode = false,
        bool allowScreenReaderKeys = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(keyChord))
            throw new ArgumentException("key cannot be empty.");

        var parts = ParseKeyChord(keyChord);
        if (parts.Count == 0)
            throw new ArgumentException($"Invalid key chord: '{keyChord}'");

        var resolved = new List<(ushort Vk, bool Ext, bool ShiftImplied, bool IsPlusToken)>();
        bool hasExplicitShift = false;
        bool hasNonShiftModifier = false;
        var seenVks = new HashSet<ushort>();

        foreach (var part in parts)
        {
            if (!TryResolveKey(part, out ushort vk, out bool ext, out bool shift))
                throw new ArgumentException($"Unknown key name '{part}' in chord '{keyChord}'.");
            if (!seenVks.Add(vk))
                throw new ArgumentException($"Duplicate key '{part}' in chord '{keyChord}'.");
            if (vk is 0x10 or 0xA0 or 0xA1) hasExplicitShift = true;
            if (vk is 0x11 or 0xA2 or 0xA3 or 0x12 or 0xA4 or 0xA5 or 0x5B or 0x5C) hasNonShiftModifier = true;
            bool isPlus = part.Equals("plus", StringComparison.OrdinalIgnoreCase) || part == "+";
            resolved.Add((vk, ext, shift, isPlus));
        }

        var finalKeys = new List<(ushort Vk, bool Ext)>(resolved.Count + 1);
        bool needsImplicitShift = false;
        foreach (var item in resolved)
        {
            // Do NOT inject implicit Shift for "ctrl++" / "ctrl+plus" / "win++" / "alt++" when Ctrl/Alt/Win is held!
            if (item.ShiftImplied && !(item.IsPlusToken && hasNonShiftModifier))
                needsImplicitShift = true;
            finalKeys.Add((item.Vk, item.Ext));
        }

        if (needsImplicitShift && !hasExplicitShift)
            finalKeys.Insert(0, (0xA0, false));

        if (!allowScreenReaderKeys)
        {
            string? guardReason = CheckScreenReaderKeyGuard(finalKeys);
            if (guardReason != null)
                throw new InvalidOperationException(guardReason);
        }

        int effectiveHold = holdMs > 0 ? Math.Clamp(holdMs, 10, 15000) : (useScanCode ? 65 : 15);

        // Press all down in order, hold, then release in reverse order (even if cancelled).
        var pressed = new List<HeldKeyEntry>();
        try
        {
            foreach (var (vk, ext) in finalKeys)
            {
                ct.ThrowIfCancellationRequested();
                var held = SendKeyEvent(vk, ext, keyUp: false, useScanCode: useScanCode);
                pressed.Add(held);
                SleepCancellable(12, ct);
            }
            if (effectiveHold > 0)
                SleepCancellable(effectiveHold, ct);
        }
        finally
        {
            for (int i = pressed.Count - 1; i >= 0; i--)
            {
                var held = pressed[i];
                try
                {
                    ReleaseHeldKey(held);
                }
                catch
                {
                    UntrackHeldKey(held);
                }
                if (i > 0) Thread.Sleep(8);
            }
        }
    }

    public void HoldKey(
        string keyChord,
        int durationMs,
        bool useScanCode = true,
        bool allowScreenReaderKeys = false,
        CancellationToken ct = default)
    {
        PressKey(
            keyChord,
            holdMs: Math.Clamp(durationMs, 30, 15000),
            useScanCode: useScanCode,
            allowScreenReaderKeys: allowScreenReaderKeys,
            ct: ct);
    }

    private static IntPtr GetTargetKeyboardLayout()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            uint tid = GetWindowThreadProcessId(fg, out _);
            if (tid != 0)
            {
                IntPtr hkl = GetKeyboardLayout(tid);
                if (hkl != IntPtr.Zero)
                    return hkl;
            }
        }
        return GetKeyboardLayout(0);
    }

    internal static (ushort Scan, bool Extended) ResolveScanCode(ushort vk, bool extendedHint, IntPtr hkl)
    {
        if (ExplicitScanCodes.TryGetValue(vk, out var explicitMap))
        {
            return (explicitMap.Scan, extendedHint || explicitMap.Extended);
        }

        uint vscEx = MapVirtualKeyExW(vk, MAPVK_VK_TO_VSC_EX, hkl);
        bool isExt = extendedHint || ExtendedKeys.Contains(vk);
        ushort scan = 0;

        if (vscEx != 0)
        {
            uint prefix = vscEx & 0xFF00u;
            if (prefix == 0xE000u || prefix == 0xE100u)
                isExt = true;
            scan = (ushort)(vscEx & 0xFFu);
        }

        if (scan == 0)
        {
            uint fallback = MapVirtualKeyExW(vk, MAPVK_VK_TO_VSC, hkl);
            scan = (ushort)(fallback & 0xFFu);
        }

        return (scan, isExt);
    }

    /// <summary>
    /// Queries the target window's Korean/English IME status safely using ImmGetDefaultIMEWnd +
    /// SendMessageTimeoutW(SMTO_ABORTIFHUNG, 200ms) so hung apps never block the server.
    /// </summary>
    public ImeStateInfo GetImeState(IntPtr hwnd)
    {
        var info = new ImeStateInfo { Available = false, Mode = "unknown" };
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return info;

        uint tid = GetWindowThreadProcessId(hwnd, out _);
        IntPtr hkl = tid != 0 ? GetKeyboardLayout(tid) : GetKeyboardLayout(0);
        int langId = (int)(hkl.ToInt64() & 0xFFFF);
        int primaryLang = langId & 0x3FF;
        info.KeyboardLayout = $"0x{hkl.ToInt64() & 0xFFFFFFFFL:X8}";

        IntPtr imeWnd = ImmGetDefaultIMEWnd(hwnd);
        if (imeWnd == IntPtr.Zero)
            return info;

        bool openOk = SendMessageTimeoutW(
            imeWnd,
            WM_IME_CONTROL,
            (UIntPtr)IMC_GETOPENSTATUS,
            IntPtr.Zero,
            SMTO_ABORTIFHUNG,
            200,
            out UIntPtr openResult) != IntPtr.Zero;

        bool convOk = SendMessageTimeoutW(
            imeWnd,
            WM_IME_CONTROL,
            (UIntPtr)IMC_GETCONVERSIONMODE,
            IntPtr.Zero,
            SMTO_ABORTIFHUNG,
            200,
            out UIntPtr convResult) != IntPtr.Zero;

        if (!openOk && !convOk)
            return info;

        bool isOpen = openOk && openResult != UIntPtr.Zero;
        int convMode = convOk ? unchecked((int)convResult.ToUInt64()) : 0;

        info.Available = true;
        info.IsOpen = isOpen;
        info.ConversionMode = convMode;

        if (primaryLang == 0x12) // LANG_KOREAN (0x12)
        {
            bool hangulActive = convOk ? (convMode & ImeCmodeNative) != 0 : isOpen;
            info.Mode = hangulActive ? "hangul" : "english";
        }
        else
        {
            info.Mode = (isOpen && (convMode & ImeCmodeNative) != 0) ? "native_ime" : "english";
        }

        return info;
    }

    internal static bool TryResolveKey(string token, out ushort vk, out bool extended, out bool impliesShift)
    {
        vk = 0;
        extended = false;
        impliesShift = false;
        string t = token.Trim();
        if (string.IsNullOrEmpty(t)) return false;

        if (KeyMap.TryGetValue(t, out var mapped))
        {
            vk = mapped.Vk;
            extended = mapped.Extended;
            impliesShift = mapped.ImpliesShift;
            return true;
        }

        if (t.Length == 1)
        {
            char c = t[0];
            if (c is >= 'a' and <= 'z')
            {
                vk = (ushort)char.ToUpperInvariant(c);
                return true;
            }
            if (c is >= 'A' and <= 'Z')
            {
                vk = (ushort)c;
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                vk = (ushort)c;
                return true;
            }

            short scan = VkKeyScanExW(c, GetTargetKeyboardLayout());
            if (scan != -1)
            {
                vk = (ushort)(scan & 0xFF);
                int shiftState = (scan >> 8) & 0xFF;
                impliesShift = (shiftState & 1) != 0;
                extended = ExtendedKeys.Contains(vk);
                return true;
            }
        }

        return false;
    }

    private HeldKeyEntry SendKeyEvent(ushort vk, bool extended, bool keyUp, bool useScanCode = false)
    {
        IntPtr hkl = GetTargetKeyboardLayout();
        var (scan, isExt) = ResolveScanCode(vk, extended, hkl);

        uint flags = 0;
        if (isExt) flags |= KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= KEYEVENTF_KEYUP;

        bool actualScanMode = useScanCode && scan != 0;
        ushort outVk = vk;
        if (actualScanMode)
        {
            // Pure hardware scan-code event (KEYEVENTF_SCANCODE with wVk=0) for DirectInput/RawInput games
            flags |= KEYEVENTF_SCANCODE;
            outVk = 0;
        }

        var entry = new HeldKeyEntry(vk, scan, isExt, actualScanMode);
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = outVk,
                        wScan = scan,
                        dwFlags = flags
                    }
                }
            }
        };

        SendInputsOrThrow(inputs, keyUp ? "key_up" : "key_down");

        if (keyUp) UntrackHeldKey(entry);
        else TrackHeldKey(entry);

        return entry;
    }

    private void ReleaseHeldKey(HeldKeyEntry held)
    {
        uint flags = KEYEVENTF_KEYUP;
        if (held.Extended) flags |= KEYEVENTF_EXTENDEDKEY;
        ushort outVk = held.Vk;
        if (held.UseScanCode && held.Scan != 0)
        {
            flags |= KEYEVENTF_SCANCODE;
            outVk = 0;
        }

        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = outVk,
                        wScan = held.Scan,
                        dwFlags = flags
                    }
                }
            }
        };

        try
        {
            SendInputsOrThrow(inputs, "key_up");
        }
        finally
        {
            UntrackHeldKey(held);
        }
    }

    private void SendMouseEvent(int normX, int normY, uint flags, string action = "mouse_event")
    {
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT { dx = normX, dy = normY, dwFlags = flags }
                }
            }
        };
        SendInputsOrThrow(inputs, action);
    }

    private void SendWheelEvent(uint flag, int delta)
    {
        var inputs = new[]
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion
                {
                    mi = new MOUSEINPUT { mouseData = unchecked((uint)delta), dwFlags = flag }
                }
            }
        };
        SendInputsOrThrow(inputs, "mouse_wheel");
    }

    private static (uint Down, uint Up) ResolveMouseButton(string button)
    {
        return (button ?? "left").Trim().ToLowerInvariant() switch
        {
            "right" or "r" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" or "m" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            "left" or "l" or "" => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
            _ => throw new ArgumentException($"Unknown mouse button '{button}'. Supported: left, right, middle.")
        };
    }

    // --- Safe Win32 Clipboard Handling (HWND_MESSAGE owner + Win+V/Cloud exclusion + OLE/total-cap protection) ---

    private sealed class ClipboardSnapshot
    {
        public bool Opened { get; init; }
        public bool HasNonPreservableContent { get; init; }
        public List<(uint Format, byte[] Data)> Formats { get; init; } = new();
    }

    private static bool IsPrivacyExclusionFormat(uint fmt)
    {
        return fmt != 0 &&
               (fmt == FmtExcludeFromMonitor.Value ||
                fmt == FmtCanIncludeInHistory.Value ||
                fmt == FmtCanUploadToCloud.Value);
    }

    internal static bool IsSafePreservableClipboardFormat(uint fmt)
    {
        if (NonHGlobalClipboardFormats.Contains(fmt)) return false;
        if (fmt is >= 0x0200 and <= 0x03FF) return false; // CF_PRIVATEFIRST..CF_GDIOBJLAST
        if (UnsafeRegisteredClipboardFormats.Value.Contains(fmt)) return false;
        return true;
    }

    private static IntPtr CreateClipboardMessageWindow()
    {
        return CreateWindowExW(
            0,
            "STATIC",
            "",
            0,
            0, 0, 0, 0,
            HWND_MESSAGE,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);
    }

    private static void SetClipboardDwordFormat(uint fmt, uint value)
    {
        if (fmt == 0) return;
        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)4);
        if (hGlobal == IntPtr.Zero) return;
        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return;
        }
        try
        {
            Marshal.WriteInt32(ptr, unchecked((int)value));
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
        if (SetClipboardData(fmt, hGlobal) == IntPtr.Zero)
            GlobalFree(hGlobal);
    }

    private static void ApplyClipboardPrivacyExclusions()
    {
        SetClipboardDwordFormat(FmtExcludeFromMonitor.Value, 0);
        SetClipboardDwordFormat(FmtCanIncludeInHistory.Value, 0);
        SetClipboardDwordFormat(FmtCanUploadToCloud.Value, 0);
    }

    private static ClipboardSnapshot TrySnapshotClipboard(bool abortOnNonPreservable)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    var allFormats = new List<uint>();
                    uint fmt = 0;
                    while ((fmt = EnumClipboardFormats(fmt)) != 0)
                    {
                        allFormats.Add(fmt);
                    }

                    bool hasNonPreservable = false;
                    foreach (uint f in allFormats)
                    {
                        if (IsPrivacyExclusionFormat(f)) continue;
                        if (!IsSafePreservableClipboardFormat(f))
                        {
                            hasNonPreservable = true;
                            break;
                        }
                    }

                    // If clipboard holds OLE / delayed-render / GDI handle data and we can skip clipboard ("auto"),
                    // return immediately without calling GetClipboardData on anything.
                    if (hasNonPreservable && abortOnNonPreservable)
                    {
                        return new ClipboardSnapshot
                        {
                            Opened = true,
                            HasNonPreservableContent = true
                        };
                    }

                    var snapshot = new List<(uint Format, byte[] Data)>();
                    long totalBytes = 0;

                    foreach (uint f in allFormats)
                    {
                        if (IsPrivacyExclusionFormat(f)) continue;
                        if (!IsSafePreservableClipboardFormat(f)) continue;

                        IntPtr hData = GetClipboardData(f);
                        if (hData == IntPtr.Zero) continue;

                        ulong size = GlobalSize(hData).ToUInt64();
                        if (size == 0) continue;

                        if (size > (ulong)MaxClipboardTotalBackupBytes ||
                            totalBytes + (long)size > MaxClipboardTotalBackupBytes)
                        {
                            hasNonPreservable = true;
                            if (abortOnNonPreservable)
                                break;
                            continue;
                        }

                        IntPtr ptr = GlobalLock(hData);
                        if (ptr == IntPtr.Zero) continue;
                        try
                        {
                            byte[] buf = new byte[(int)size];
                            Marshal.Copy(ptr, buf, 0, buf.Length);
                            snapshot.Add((f, buf));
                            totalBytes += buf.Length;
                        }
                        finally
                        {
                            GlobalUnlock(hData);
                        }
                    }

                    return new ClipboardSnapshot
                    {
                        Opened = true,
                        HasNonPreservableContent = hasNonPreservable,
                        Formats = snapshot
                    };
                }
                finally
                {
                    CloseClipboard();
                }
            }
            Thread.Sleep(15);
        }

        return new ClipboardSnapshot { Opened = false };
    }

    private static bool TryEmptyClipboard()
    {
        IntPtr ownerHwnd = CreateClipboardMessageWindow();
        if (ownerHwnd == IntPtr.Zero) return false;
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (OpenClipboard(ownerHwnd))
                {
                    try
                    {
                        return EmptyClipboard();
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(15);
            }
            return false;
        }
        finally
        {
            DestroyWindow(ownerHwnd);
        }
    }

    private static void TryRestoreClipboard(List<(uint Format, byte[] Data)> snapshot)
    {
        IntPtr ownerHwnd = CreateClipboardMessageWindow();
        if (ownerHwnd == IntPtr.Zero) return;
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (OpenClipboard(ownerHwnd))
                {
                    try
                    {
                        if (!EmptyClipboard()) return;
                        ApplyClipboardPrivacyExclusions();

                        foreach (var (fmt, data) in snapshot)
                        {
                            if (data.Length == 0 || IsPrivacyExclusionFormat(fmt)) continue;
                            IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
                            if (hGlobal == IntPtr.Zero) continue;
                            IntPtr ptr = GlobalLock(hGlobal);
                            if (ptr == IntPtr.Zero)
                            {
                                GlobalFree(hGlobal);
                                continue;
                            }
                            try
                            {
                                Marshal.Copy(data, 0, ptr, data.Length);
                            }
                            finally
                            {
                                GlobalUnlock(hGlobal);
                            }
                            if (SetClipboardData(fmt, hGlobal) == IntPtr.Zero)
                            {
                                GlobalFree(hGlobal);
                            }
                        }
                        return;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(15);
            }
        }
        finally
        {
            DestroyWindow(ownerHwnd);
        }
    }

    private static bool TrySetClipboardText(string text)
    {
        IntPtr ownerHwnd = CreateClipboardMessageWindow();
        if (ownerHwnd == IntPtr.Zero) return false;
        try
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (OpenClipboard(ownerHwnd))
                {
                    try
                    {
                        if (!EmptyClipboard()) return false;
                        ApplyClipboardPrivacyExclusions();

                        int bytes = (text.Length + 1) * 2;
                        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
                        if (hGlobal == IntPtr.Zero) return false;
                        IntPtr ptr = GlobalLock(hGlobal);
                        if (ptr == IntPtr.Zero)
                        {
                            GlobalFree(hGlobal);
                            return false;
                        }
                        try
                        {
                            Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                            Marshal.WriteInt16(ptr, text.Length * 2, 0);
                        }
                        finally
                        {
                            GlobalUnlock(hGlobal);
                        }
                        if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                        {
                            GlobalFree(hGlobal);
                            return false;
                        }
                        return true;
                    }
                    finally
                    {
                        CloseClipboard();
                    }
                }
                Thread.Sleep(15);
            }
            return false;
        }
        finally
        {
            DestroyWindow(ownerHwnd);
        }
    }
}
