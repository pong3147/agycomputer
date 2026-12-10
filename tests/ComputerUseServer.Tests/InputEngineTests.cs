using Xunit;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer.Tests;

public class InputEngineTests
{
    [Theory]
    [InlineData("+", new[] { "plus" })]
    [InlineData("ctrl++", new[] { "ctrl", "plus" })]
    [InlineData("ctrl+shift++", new[] { "ctrl", "shift", "plus" })]
    [InlineData("ctrl + +", new[] { "ctrl", "plus" })]
    [InlineData("ctrl+plus", new[] { "ctrl", "plus" })]
    [InlineData("alt++", new[] { "alt", "plus" })]
    [InlineData("win++", new[] { "win", "plus" })]
    [InlineData("ctrl+s", new[] { "ctrl", "s" })]
    [InlineData("Control_L+Shift_L+period", new[] { "Control_L", "Shift_L", "period" })]
    [InlineData("KP_0", new[] { "KP_0" })]
    [InlineData("W", new[] { "W" })]
    public void ParseKeyChordHandlesLiteralPlusAndStandardChords(string chord, string[] expected)
    {
        var parsed = InputEngine.ParseKeyChord(chord);
        Assert.Equal(expected, parsed);

        foreach (var token in parsed)
        {
            Assert.True(InputEngine.TryResolveKey(token, out ushort vk, out _, out _),
                $"Token '{token}' from chord '{chord}' should resolve.");
            Assert.NotEqual((ushort)0, vk);
        }
    }

    [Theory]
    [InlineData("ctrl+")]
    [InlineData("+++")]
    [InlineData("++")]
    [InlineData("+ctrl")]
    [InlineData("ctrl++s")]
    public void ParseKeyChordRejectsMalformedChords(string badChord)
    {
        Assert.Throws<ArgumentException>(() => InputEngine.ParseKeyChord(badChord));
    }

    [Theory]
    [InlineData("ctrl++", (ushort)0xA2)]
    [InlineData("ctrl+plus", (ushort)0xA2)]
    [InlineData("alt++", (ushort)0xA4)]
    [InlineData("win++", (ushort)0x5B)]
    public void PlusChordsWithNonShiftModifiersDoNotInjectImplicitShift(string chord, ushort expectedModifierVk)
    {
        var events = new List<INPUT>();
        using var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                events.AddRange(inputs);
                return (uint)inputs.Length;
            }
        };

        engine.PressKey(chord, holdMs: 10, useScanCode: false);

        var downs = events.Where(e => e.type == INPUT_KEYBOARD && (e.U.ki.dwFlags & KEYEVENTF_KEYUP) == 0).Select(e => e.U.ki.wVk).ToList();
        var ups = events.Where(e => e.type == INPUT_KEYBOARD && (e.U.ki.dwFlags & KEYEVENTF_KEYUP) != 0).Select(e => e.U.ki.wVk).ToList();

        // ImpliesShift must NOT be applied when Ctrl/Alt/Win is held with '+' / 'plus'.
        Assert.DoesNotContain((ushort)0xA0, downs);
        Assert.DoesNotContain((ushort)0x10, downs);
        Assert.Equal(new ushort[] { expectedModifierVk, 0xBB }, downs);
        Assert.Equal(new ushort[] { 0xBB, expectedModifierVk }, ups);
        Assert.Equal(0, engine.HeldKeyCount);
    }

    [Fact]
    public void StandalonePlusStillAppliesImplicitShift()
    {
        var events = new List<INPUT>();
        using var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                events.AddRange(inputs);
                return (uint)inputs.Length;
            }
        };

        engine.PressKey("+", holdMs: 10, useScanCode: false);
        var downs = events.Where(e => e.type == INPUT_KEYBOARD && (e.U.ki.dwFlags & KEYEVENTF_KEYUP) == 0).Select(e => e.U.ki.wVk).ToList();
        Assert.Equal(new ushort[] { 0xA0, 0xBB }, downs);
    }

    [Theory]
    [InlineData("hangul", (ushort)0x15, (ushort)0x38, true)]
    [InlineData("hanja", (ushort)0x19, (ushort)0x1D, true)]
    [InlineData("rctrl", (ushort)0xA3, (ushort)0x1D, true)]
    [InlineData("ralt", (ushort)0xA5, (ushort)0x38, true)]
    public void ExtendedScanCodesAreAccurateForKoreanAndRightModifiers(
        string keyName, ushort expectedVk, ushort expectedScan, bool expectedExtended)
    {
        Assert.True(InputEngine.TryResolveKey(keyName, out ushort vk, out bool resolvedExt, out bool impliesShift));
        Assert.Equal(expectedVk, vk);
        Assert.Equal(expectedExtended, resolvedExt);
        Assert.False(impliesShift);

        var (scan, isExt) = InputEngine.ResolveScanCode(vk, resolvedExt, IntPtr.Zero);
        Assert.Equal(expectedScan, scan);
        Assert.Equal(expectedExtended, isExt);

        var events = new List<INPUT>();
        using var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                events.AddRange(inputs);
                return (uint)inputs.Length;
            }
        };

        engine.PressKey(keyName, holdMs: 10, useScanCode: true);
        Assert.Equal(2, events.Count);

        var down = events[0].U.ki;
        var up = events[1].U.ki;
        Assert.Equal((ushort)0, down.wVk);
        Assert.Equal(expectedScan, down.wScan);
        Assert.True((down.dwFlags & KEYEVENTF_SCANCODE) != 0);
        Assert.True((down.dwFlags & KEYEVENTF_EXTENDEDKEY) != 0);
        Assert.Equal((uint)0, down.dwFlags & KEYEVENTF_KEYUP);

        Assert.Equal((ushort)0, up.wVk);
        Assert.Equal(expectedScan, up.wScan);
        Assert.True((up.dwFlags & KEYEVENTF_SCANCODE) != 0);
        Assert.True((up.dwFlags & KEYEVENTF_EXTENDEDKEY) != 0);
        Assert.True((up.dwFlags & KEYEVENTF_KEYUP) != 0);
    }

    [Theory]
    [InlineData("ctrl+alt+\\")]
    [InlineData("insert+q")]
    [InlineData("insert+a")]
    [InlineData("capslock+n")]
    public void ScreenReaderKeyGuardBlocksByDefaultAndAllowsWhenOptedIn(string chord)
    {
        var events = new List<INPUT>();
        using var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                events.AddRange(inputs);
                return (uint)inputs.Length;
            }
        };

        // Blocked by default (allowScreenReaderKeys = false) with ZERO SendInput calls!
        var ex = Assert.Throws<InvalidOperationException>(() =>
            engine.PressKey(chord, holdMs: 10, allowScreenReaderKeys: false));
        Assert.Contains("Blocked screen-reader", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(events);

        // Allowed when explicitly opted in (allowScreenReaderKeys = true)
        engine.PressKey(chord, holdMs: 10, allowScreenReaderKeys: true);
        Assert.True(events.Count >= 4);
        Assert.Equal(0, engine.HeldKeyCount);
    }

    [Theory]
    [InlineData("ctrl+c")]
    [InlineData("insert")]
    [InlineData("capslock")]
    public void ScreenReaderKeyGuardAllowsNormalChordsAndStandaloneKeys(string chord)
    {
        var events = new List<INPUT>();
        using var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                events.AddRange(inputs);
                return (uint)inputs.Length;
            }
        };

        engine.PressKey(chord, holdMs: 10, allowScreenReaderKeys: false);
        Assert.True(events.Count >= 2);
        Assert.Equal(0, engine.HeldKeyCount);
    }

    [Fact]
    public void CheckScreenReaderKeyGuardDirectUnitChecks()
    {
        Assert.NotNull(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0xA2, false), (0xA4, false), (0xDC, false) }));
        Assert.NotNull(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0x2D, true), ((ushort)'Q', false) }));
        Assert.NotNull(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0x14, false), ((ushort)'N', false) }));

        Assert.Null(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0xA2, false), ((ushort)'C', false) }));
        Assert.Null(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0x2D, true) }));
        Assert.Null(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0x14, false) }));
    }

    [Fact]
    public void ToVirtualDesktopAbsoluteForRectHasZeroPixelDriftAcrossSingleAndNegativeMultiMonitor()
    {
        // Single monitor 1920x1080: every X in 0..1919 and Y in 0..1079 must round-trip with 0px drift.
        for (int x = 0; x < 1920; x++)
        {
            var (nx, _) = InputEngine.ToVirtualDesktopAbsoluteForRect(x, 0, 0, 0, 1920, 1080);
            int decodedX = (int)Math.Floor((nx * 1920L) / 65536.0);
            Assert.Equal(x, decodedX);
        }

        for (int y = 0; y < 1080; y++)
        {
            var (_, ny) = InputEngine.ToVirtualDesktopAbsoluteForRect(0, y, 0, 0, 1920, 1080);
            int decodedY = (int)Math.Floor((ny * 1080L) / 65536.0);
            Assert.Equal(y, decodedY);
        }

        // Dual monitor with left secondary display at negative X (left=-1920, width=3840).
        const int vLeft = -1920;
        const int vTop = -200;
        const int vWidth = 3840;
        const int vHeight = 1280;
        for (int x = vLeft; x < vLeft + vWidth; x++)
        {
            var (nx, _) = InputEngine.ToVirtualDesktopAbsoluteForRect(x, 0, vLeft, vTop, vWidth, vHeight);
            int decodedX = vLeft + (int)Math.Floor((nx * (long)vWidth) / 65536.0);
            Assert.Equal(x, decodedX);
        }

        // Clamping out-of-bounds coordinates
        var (minX, minY) = InputEngine.ToVirtualDesktopAbsoluteForRect(-5000, -5000, vLeft, vTop, vWidth, vHeight);
        Assert.Equal((0, 0), (minX, minY));
        var (maxX, maxY) = InputEngine.ToVirtualDesktopAbsoluteForRect(5000, 5000, vLeft, vTop, vWidth, vHeight);
        Assert.Equal((65535, 65535), (maxX, maxY));
    }

    [Fact]
    public void TypeTextNeverSplitsUtf16SurrogatePairsAcrossSendInputBatches()
    {
        var batches = new List<INPUT[]>();
        using var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                batches.Add(inputs.ToArray());
                return (uint)inputs.Length;
            }
        };

        // 31 BMP chars = 62 INPUT events (batch cap is 64). Placing a 2-unit UTF-16 surrogate pair
        // ("🎉" = \uD83C\uDF89 = 4 INPUT events) right at char index 31 forces a pre-flush so the
        // surrogate pair is NEVER split across batches!
        string payload = new string('a', 31) + "🎉" + new string('b', 31) + "🚀😀" + "z";
        string method = engine.TypeText(payload, method: "unicode");
        Assert.Equal("unicode", method);
        Assert.True(batches.Count >= 2);

        foreach (var batch in batches)
        {
            Assert.True(batch.Length <= 64, $"Batch exceeded 64 events: {batch.Length}");
            var unicodeDownChars = batch
                .Where(e => e.type == INPUT_KEYBOARD &&
                            (e.U.ki.dwFlags & KEYEVENTF_UNICODE) != 0 &&
                            (e.U.ki.dwFlags & KEYEVENTF_KEYUP) == 0)
                .Select(e => (char)e.U.ki.wScan)
                .ToList();

            for (int i = 0; i < unicodeDownChars.Count; i++)
            {
                char ch = unicodeDownChars[i];
                Assert.False(char.IsLowSurrogate(ch), $"Found orphan low surrogate at batch offset {i}.");
                if (char.IsHighSurrogate(ch))
                {
                    Assert.True(i + 1 < unicodeDownChars.Count && char.IsLowSurrogate(unicodeDownChars[i + 1]),
                        $"High surrogate at batch offset {i} was split from its low surrogate across a SendInput batch boundary!");
                    i++; // Consume matched low surrogate
                }
            }
        }
    }

    [Fact]
    public void TypeTextWithSensitiveFlagForbidsClipboardEvenWhenRequested()
    {
        var events = new List<INPUT>();
        using var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                events.AddRange(inputs);
                return (uint)inputs.Length;
            }
        };

        string method = engine.TypeText("s3cr3tP@ss!", method: "clipboard", sensitive: true);
        Assert.Equal("unicode", method);
        Assert.NotEmpty(events);
        Assert.All(events, e =>
        {
            Assert.Equal(INPUT_KEYBOARD, e.type);
            Assert.True((e.U.ki.dwFlags & KEYEVENTF_UNICODE) != 0);
        });
    }

    [Fact]
    public void ClickRejectsUnknownOrNonModifierKeysAndReleasesValidModifiersInReverseOrder()
    {
        var events = new List<INPUT>();
        using var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                events.AddRange(inputs);
                return (uint)inputs.Length;
            }
        };

        // Unknown modifier, non-modifier key, and empty modifier must throw ArgumentException with 0 events sent.
        Assert.Throws<ArgumentException>(() => engine.Click(100, 100, modifiers: new[] { "not_a_modifier" }));
        Assert.Throws<ArgumentException>(() => engine.Click(100, 100, modifiers: new[] { "a" }));
        Assert.Throws<ArgumentException>(() => engine.Click(100, 100, modifiers: new[] { "" }));
        Assert.Empty(events);

        // Valid modifiers: press ctrl -> shift, click, release shift -> ctrl
        engine.Click(100, 100, button: "left", clickCount: 1, modifiers: new[] { "ctrl", "shift" }, holdMs: 0);
        var keyDowns = events.Where(e => e.type == INPUT_KEYBOARD && (e.U.ki.dwFlags & KEYEVENTF_KEYUP) == 0).Select(e => e.U.ki.wVk).ToList();
        var keyUps = events.Where(e => e.type == INPUT_KEYBOARD && (e.U.ki.dwFlags & KEYEVENTF_KEYUP) != 0).Select(e => e.U.ki.wVk).ToList();
        Assert.Equal(new ushort[] { 0xA2, 0xA0 }, keyDowns);
        Assert.Equal(new ushort[] { 0xA0, 0xA2 }, keyUps);
        Assert.Equal(0, engine.HeldKeyCount);
        Assert.Equal(0, engine.HeldMouseButtonCount);
    }

    [Fact]
    public void PressKeyRejectsUnknownKeys()
    {
        using var engine = new InputEngine { SendInputOverride = inputs => (uint)inputs.Length };
        Assert.Throws<ArgumentException>(() => engine.PressKey("ctrl+not_a_real_key_xyz"));
    }

    [Fact]
    public void SendInputReturningZeroOrPartialDropThrowsUipiErrorAndReleasesHeldInputs()
    {
        using var engine = new InputEngine
        {
            SendInputOverride = _ => 0
        };

        var ex1 = Assert.Throws<InvalidOperationException>(() => engine.MoveMouse(100, 100));
        Assert.Contains("UIPI", ex1.Message, StringComparison.OrdinalIgnoreCase);

        var ex2 = Assert.Throws<InvalidOperationException>(() => engine.PressKey("ctrl++"));
        Assert.Contains("UIPI", ex2.Message, StringComparison.OrdinalIgnoreCase);

        var ex3 = Assert.Throws<InvalidOperationException>(() => engine.TypeText("hello"));
        Assert.Contains("UIPI", ex3.Message, StringComparison.OrdinalIgnoreCase);

        // Partial SendInput drop: accept only 1 of 4 events, verify emergency release runs & exception mentions partial drop.
        var recordedBatches = new List<INPUT[]>();
        int callNum = 0;
        using var partialEngine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                callNum++;
                recordedBatches.Add(inputs.ToArray());
                return callNum == 1 ? 1u : (uint)inputs.Length;
            }
        };

        var exPartial = Assert.Throws<InvalidOperationException>(() => partialEngine.TypeText("ab", method: "unicode"));
        Assert.Contains("partial", exPartial.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(recordedBatches.Count >= 2, "Expected emergency key-up release batch after partial drop.");
        Assert.True((recordedBatches[1][0].U.ki.dwFlags & KEYEVENTF_KEYUP) != 0);
    }

    [Fact]
    public void HoldKeyWithMockedSendInputDeterministicallyReleasesModifiersInReverseOrderOnCancel()
    {
        var events = new List<INPUT>();
        using var cts = new CancellationTokenSource();
        int keyDownCount = 0;

        using var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                events.AddRange(inputs);
                foreach (var inp in inputs)
                {
                    if (inp.type == INPUT_KEYBOARD && (inp.U.ki.dwFlags & KEYEVENTF_KEYUP) == 0)
                    {
                        keyDownCount++;
                        // Cancel deterministically right after both Shift and W go down (no wall-clock race!).
                        if (keyDownCount == 2)
                            cts.Cancel();
                    }
                }
                return (uint)inputs.Length;
            }
        };

        Assert.ThrowsAny<OperationCanceledException>(() =>
            engine.HoldKey("shift+w", durationMs: 2000, useScanCode: true, ct: cts.Token));

        var downs = events.Where(e => e.type == INPUT_KEYBOARD && (e.U.ki.dwFlags & KEYEVENTF_KEYUP) == 0).ToList();
        var ups = events.Where(e => e.type == INPUT_KEYBOARD && (e.U.ki.dwFlags & KEYEVENTF_KEYUP) != 0).ToList();

        Assert.Equal(2, downs.Count);
        Assert.Equal(2, ups.Count);
        Assert.All(events, e => Assert.True((e.U.ki.dwFlags & KEYEVENTF_SCANCODE) != 0));
        // Reverse release order: W up first, then Shift up.
        Assert.Equal(downs[1].U.ki.wScan, ups[0].U.ki.wScan);
        Assert.Equal(downs[0].U.ki.wScan, ups[1].U.ki.wScan);
        Assert.Equal(0, engine.HeldKeyCount);
    }

    [Fact]
    public void ScreenReaderKeyGuardAllowsStandardCtrlShiftInsertAndBlocksOtherInsertChords()
    {
        // Standard 2-key copy/paste chords allowed
        Assert.Null(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0xA2, false), (0x2D, true) })); // Ctrl+Insert
        Assert.Null(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0xA0, false), (0x2D, true) })); // Shift+Insert

        // Reversed Insert-first or 3-key combinations still blocked
        Assert.NotNull(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0x2D, true), (0xA2, false) })); // Insert+Ctrl
        Assert.NotNull(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0x2D, true), (0xA0, false) })); // Insert+Shift
        Assert.NotNull(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0xA2, false), (0xA0, false), (0x2D, true) })); // Ctrl+Shift+Insert
        Assert.NotNull(InputEngine.CheckScreenReaderKeyGuard(new (ushort, bool)[] { (0x2D, true), (0xA2, false), (0x1B, false) })); // Insert+Ctrl+Esc
    }

    [Fact]
    public void TypeTextRejectsInvalidMethodName()
    {
        using var engine = new InputEngine();
        var ex = Assert.Throws<ArgumentException>(() => engine.TypeText("hello", method: "clipbord"));
        Assert.Contains("Invalid typing method", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
