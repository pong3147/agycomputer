using System.Runtime.InteropServices;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer;

public sealed class InputEngine
{
    private static readonly int InputSize = Marshal.SizeOf<INPUT>();
    private const long MaxClipboardFormatBackupBytes = 20L * 1024 * 1024;

    // Non-HGLOBAL GDI/owner-display clipboard formats that cannot be safely copied via GlobalLock/GlobalSize.
    private static readonly HashSet<uint> NonHGlobalClipboardFormats = new()
    {
        2,    // CF_BITMAP
        3,    // CF_METAFILEPICT
        4,    // CF_SYLK
        9,    // CF_PALETTE
        14,   // CF_ENHMETAFILE
        0x80, // CF_OWNERDISPLAY
        0x81, // CF_DSPTEXT
        0x82, // CF_DSPBITMAP
        0x83, // CF_DSPMETAFILEPICT
        0x8E  // CF_DSPENHMETAFILE
    };

    internal Func<INPUT[], uint>? SendInputOverride { get; set; }

    // Extended virtual keys requiring KEYEVENTF_EXTENDEDKEY
    private static readonly HashSet<ushort> ExtendedKeys = new()
    {
        0x21, // VK_PRIOR (PageUp)
        0x22, // VK_NEXT (PageDown)
        0x23, // VK_END
        0x24, // VK_HOME
        0x25, // VK_LEFT
        0x26, // VK_UP
        0x27, // VK_RIGHT
        0x28, // VK_DOWN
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
            ["pause"] = (0x13, false, false),
            ["menu"] = (0x5D, true, false),
            ["apps"] = (0x5D, true, false),
            ["hangul"] = (0x15, false, false),
            ["kana"] = (0x15, false, false),
            ["hanja"] = (0x19, false, false),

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

    private void SendInputsOrThrow(INPUT[] inputs, string action)
    {
        if (inputs.Length == 0) return;
        uint sent = SendInputOverride != null
            ? SendInputOverride(inputs)
            : SendInput((uint)inputs.Length, inputs, InputSize);

        if (sent == 0)
        {
            int err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"Win32 SendInput failed during {action} (err={err}). Input may be blocked by Windows UIPI (target window running elevated as Administrator) or a secure/locked desktop.");
        }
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

    private static (int NormX, int NormY) ToVirtualDesktopAbsolute(int screenX, int screenY)
    {
        int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vW = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vH = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        int nx = (int)Math.Round(((screenX - vLeft) * 65535.0) / Math.Max(1, vW - 1));
        int ny = (int)Math.Round(((screenY - vTop) * 65535.0) / Math.Max(1, vH - 1));
        return (Math.Clamp(nx, 0, 65535), Math.Clamp(ny, 0, 65535));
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

    public void Click(int screenX, int screenY, string button = "left", int clickCount = 1, IReadOnlyList<string>? modifiers = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (downFlag, upFlag) = ResolveMouseButton(button);
        int count = Math.Clamp(clickCount, 1, 3);

        var modKeys = new List<(ushort Vk, bool Ext)>();
        if (modifiers != null)
        {
            foreach (var m in modifiers)
            {
                if (TryResolveKey(m, out ushort vk, out bool ext, out _))
                    modKeys.Add((vk, ext));
            }
        }

        try
        {
            foreach (var (vk, ext) in modKeys)
                SendKeyEvent(vk, ext, keyUp: false);

            MoveMouse(screenX, screenY);
            SleepCancellable(25, ct);

            var (nx, ny) = ToVirtualDesktopAbsolute(screenX, screenY);
            for (int i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var seq = new[]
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
                                dwFlags = downFlag | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                            }
                        }
                    },
                    new INPUT
                    {
                        type = INPUT_MOUSE,
                        U = new InputUnion
                        {
                            mi = new MOUSEINPUT
                            {
                                dx = nx,
                                dy = ny,
                                dwFlags = upFlag | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                            }
                        }
                    }
                };
                SendInputsOrThrow(seq, "mouse_click");
                if (i + 1 < count) SleepCancellable(55, ct);
            }
        }
        finally
        {
            for (int i = modKeys.Count - 1; i >= 0; i--)
            {
                try { SendKeyEvent(modKeys[i].Vk, modKeys[i].Ext, keyUp: true); } catch { }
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
                var (tnx, tny) = ToVirtualDesktopAbsolute(toX, toY);
                SendMouseEvent(tnx, tny, upFlag | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, "mouse_drag_up");
            }
            catch { }
        }
    }

    /// <summary>
    /// Scrolls at (screenX, screenY). Follows ChatGPT sky convention:
    /// scrollY > 0 scrolls DOWN, scrollY < 0 scrolls UP;
    /// scrollX > 0 scrolls RIGHT, scrollX < 0 scrolls LEFT.
    /// Delta is roughly in pixels/wheel units (120 = 1 standard mouse wheel notch).
    /// </summary>
    public void Scroll(int screenX, int screenY, int scrollX, int scrollY)
    {
        MoveMouse(screenX, screenY);
        Thread.Sleep(25);

        if (scrollY != 0)
        {
            // Win32 WHEEL_DELTA: positive = scroll UP, negative = scroll DOWN -> invert scrollY
            int winDeltaY = -scrollY;
            SendWheelEvent(MOUSEEVENTF_WHEEL, winDeltaY);
        }
        if (scrollX != 0)
        {
            // Win32 HWHEEL: positive = scroll RIGHT, negative = scroll LEFT
            SendWheelEvent(MOUSEEVENTF_HWHEEL, scrollX);
        }
    }

    public string TypeText(string text, string method = "auto", bool clearFirst = false, bool pressEnter = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (clearFirst)
        {
            PressKey("ctrl+a", ct: ct);
            SleepCancellable(40, ct);
            PressKey("backspace", ct: ct);
            SleepCancellable(40, ct);
        }

        string effectiveMethod = method.ToLowerInvariant() switch
        {
            "unicode" => "unicode",
            "clipboard" => "clipboard",
            _ => (text.Length > 250 || text.Count(c => c == '\n') > 5) ? "clipboard" : "unicode"
        };

        if (effectiveMethod == "clipboard")
        {
            TypeViaClipboardPreserve(text, ct);
        }
        else
        {
            TypeViaUnicodeSendInput(text, ct);
        }

        if (pressEnter)
        {
            SleepCancellable(35, ct);
            PressKey("enter", ct: ct);
        }

        return effectiveMethod;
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

        foreach (char ch in normalized)
        {
            ct.ThrowIfCancellationRequested();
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

    private void TypeViaClipboardPreserve(string text, CancellationToken ct)
    {
        var savedFormats = TrySnapshotClipboard();
        try
        {
            if (!TrySetClipboardText(text))
            {
                TypeViaUnicodeSendInput(text, ct);
                return;
            }
            SleepCancellable(45, ct);
            PressKey("ctrl+v", ct: ct);
            int settleMs = text.Length > 2000 ? 350 : 250;
            SleepCancellable(settleMs, ct);
        }
        finally
        {
            if (savedFormats != null)
            {
                try { TryRestoreClipboard(savedFormats); } catch { }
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
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;

            if (s[i] == '+')
            {
                tokens.Add("plus");
                i++;
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                if (i < s.Length && s[i] == '+')
                    i++;
                continue;
            }

            int start = i;
            while (i < s.Length && s[i] != '+') i++;
            string tok = s[start..i].Trim();
            if (tok.Length > 0)
                tokens.Add(tok);
            if (i < s.Length && s[i] == '+')
                i++;
        }

        return tokens;
    }

    public void PressKey(string keyChord, int holdMs = 0, bool useScanCode = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(keyChord))
            throw new ArgumentException("key cannot be empty.");

        var parts = ParseKeyChord(keyChord);
        if (parts.Count == 0)
            throw new ArgumentException($"Invalid key chord: '{keyChord}'");

        var resolved = new List<(ushort Vk, bool Ext)>();
        bool needsImplicitShift = false;
        bool hasExplicitShift = false;

        foreach (var part in parts)
        {
            if (!TryResolveKey(part, out ushort vk, out bool ext, out bool shift))
                throw new ArgumentException($"Unknown key name '{part}' in chord '{keyChord}'.");
            if (vk is 0x10 or 0xA0 or 0xA1) hasExplicitShift = true;
            if (shift) needsImplicitShift = true;
            resolved.Add((vk, ext));
        }

        if (needsImplicitShift && !hasExplicitShift)
            resolved.Insert(0, (0xA0, false));

        int effectiveHold = holdMs > 0 ? Math.Clamp(holdMs, 10, 15000) : (useScanCode ? 65 : 15);

        // Press all down in order, hold, then release in reverse order (even if cancelled).
        var pressed = new List<(ushort Vk, bool Ext)>();
        try
        {
            foreach (var (vk, ext) in resolved)
            {
                ct.ThrowIfCancellationRequested();
                SendKeyEvent(vk, ext, keyUp: false, useScanCode: useScanCode);
                pressed.Add((vk, ext));
                SleepCancellable(12, ct);
            }
            if (effectiveHold > 0)
                SleepCancellable(effectiveHold, ct);
        }
        finally
        {
            for (int i = pressed.Count - 1; i >= 0; i--)
            {
                try
                {
                    SendKeyEvent(pressed[i].Vk, pressed[i].Ext, keyUp: true, useScanCode: useScanCode);
                }
                catch { }
                if (i > 0) Thread.Sleep(8);
            }
        }
    }

    public void HoldKey(string keyChord, int durationMs, bool useScanCode = true, CancellationToken ct = default)
    {
        PressKey(keyChord, holdMs: Math.Clamp(durationMs, 30, 15000), useScanCode: useScanCode, ct: ct);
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

            short scan = VkKeyScanExW(c, GetKeyboardLayout(0));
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

    private void SendKeyEvent(ushort vk, bool extended, bool keyUp, bool useScanCode = false)
    {
        uint scan = MapVirtualKeyW(vk, MAPVK_VK_TO_VSC);
        uint flags = 0;
        if (extended || ExtendedKeys.Contains(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        if (keyUp) flags |= KEYEVENTF_KEYUP;

        ushort outVk = vk;
        if (useScanCode && scan != 0)
        {
            // Pure hardware scan-code event (KEYEVENTF_SCANCODE with wVk=0) for DirectInput/RawInput games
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
                        wScan = (ushort)scan,
                        dwFlags = flags
                    }
                }
            }
        };
        SendInputsOrThrow(inputs, keyUp ? "key_up" : "key_down");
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
        return button.Trim().ToLowerInvariant() switch
        {
            "right" or "r" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" or "m" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP)
        };
    }

    private static bool IsHGlobalClipboardFormat(uint fmt)
    {
        if (NonHGlobalClipboardFormats.Contains(fmt)) return false;
        if (fmt is >= 0x0200 and <= 0x03FF) return false; // CF_PRIVATEFIRST..CF_GDIOBJLAST
        return true;
    }

    private static List<(uint Format, byte[] Data)>? TrySnapshotClipboard()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    var snapshot = new List<(uint Format, byte[] Data)>();
                    uint fmt = 0;
                    while ((fmt = EnumClipboardFormats(fmt)) != 0)
                    {
                        if (!IsHGlobalClipboardFormat(fmt)) continue;
                        IntPtr hData = GetClipboardData(fmt);
                        if (hData == IntPtr.Zero) continue;

                        ulong size = GlobalSize(hData).ToUInt64();
                        if (size == 0 || size > (ulong)MaxClipboardFormatBackupBytes) continue;

                        IntPtr ptr = GlobalLock(hData);
                        if (ptr == IntPtr.Zero) continue;
                        try
                        {
                            byte[] buf = new byte[(int)size];
                            Marshal.Copy(ptr, buf, 0, buf.Length);
                            snapshot.Add((fmt, buf));
                        }
                        finally
                        {
                            GlobalUnlock(hData);
                        }
                    }
                    return snapshot;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            Thread.Sleep(15);
        }
        return null;
    }

    private static void TryRestoreClipboard(List<(uint Format, byte[] Data)> snapshot)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    EmptyClipboard();
                    foreach (var (fmt, data) in snapshot)
                    {
                        if (data.Length == 0) continue;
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

    private static bool TrySetClipboardText(string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    EmptyClipboard();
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
}
