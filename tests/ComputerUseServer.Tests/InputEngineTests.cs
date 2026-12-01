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

    [Fact]
    public void PressKeyRejectsUnknownKeys()
    {
        var engine = new InputEngine { SendInputOverride = inputs => (uint)inputs.Length };
        Assert.Throws<ArgumentException>(() => engine.PressKey("ctrl+not_a_real_key_xyz"));
    }

    [Fact]
    public void SendInputReturningZeroThrowsUipiError()
    {
        var engine = new InputEngine
        {
            SendInputOverride = _ => 0
        };

        var ex1 = Assert.Throws<InvalidOperationException>(() => engine.MoveMouse(100, 100));
        Assert.Contains("UIPI", ex1.Message, StringComparison.OrdinalIgnoreCase);

        var ex2 = Assert.Throws<InvalidOperationException>(() => engine.PressKey("ctrl++"));
        Assert.Contains("UIPI", ex2.Message, StringComparison.OrdinalIgnoreCase);

        var ex3 = Assert.Throws<InvalidOperationException>(() => engine.TypeText("hello"));
        Assert.Contains("UIPI", ex3.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PressKeyWithMockedSendInputReleasesModifiersEvenWhenCancelled()
    {
        var events = new List<INPUT>();
        var engine = new InputEngine
        {
            SendInputOverride = inputs =>
            {
                events.AddRange(inputs);
                return (uint)inputs.Length;
            }
        };

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(60);

        Assert.ThrowsAny<OperationCanceledException>(() => engine.HoldKey("shift+w", durationMs: 2000, useScanCode: true, ct: cts.Token));

        // Verify key-down events are balanced with key-up events (KEYEVENTF_KEYUP = 0x0002)
        int downs = events.Count(e => e.type == INPUT_KEYBOARD && (e.U.ki.dwFlags & KEYEVENTF_KEYUP) == 0);
        int ups = events.Count(e => e.type == INPUT_KEYBOARD && (e.U.ki.dwFlags & KEYEVENTF_KEYUP) != 0);
        Assert.True(downs > 0);
        Assert.Equal(downs, ups);
    }
}
