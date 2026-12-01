using Xunit;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer.Tests;

public class WindowManagerOcclusionTests
{
    [Theory]
    [InlineData(WS_EX_LAYERED | WS_EX_TRANSPARENT, false, 0u, (byte)255, true)]
    [InlineData(WS_EX_LAYERED, true, LWA_ALPHA, (byte)0, true)]
    [InlineData(WS_EX_LAYERED, true, LWA_ALPHA, (byte)255, false)]
    [InlineData(WS_EX_TRANSPARENT, false, 0u, (byte)0, false)]
    [InlineData(0L, false, 0u, (byte)0, false)]
    public void IsClickThroughOverlayStyleClassifiesWindowStylesAccurately(
        long exStyle, bool hasLayeredAttrs, uint layeredFlags, byte layeredAlpha, bool expected)
    {
        bool actual = WindowManager.IsClickThroughOverlayStyle(exStyle, hasLayeredAttrs, layeredFlags, layeredAlpha);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("xvsrd.exe", 1920, 1080, 1920, 1080, false, true)]
    [InlineData("xvsrdwow64.exe", 1728, 972, 1920, 1080, false, true)]
    [InlineData("xvsrd.exe", 1920, 1080, 1920, 1080, true, false)]
    [InlineData("xvsrd.exe", 400, 300, 1920, 1080, false, false)]
    [InlineData("chrome.exe", 1920, 1080, 1920, 1080, false, false)]
    public void IsScreenCurtainCandidateIdentifiesSenseReaderCurtainOnly(
        string exeName, int width, int height, int monWidth, int monHeight, bool isClickThrough, bool expected)
    {
        bool actual = WindowManager.IsScreenCurtainCandidate(exeName, width, height, monWidth, monHeight, isClickThrough);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildScreenCurtainBlockedMessageExplainsPrivacyAndAlternatives()
    {
        var hit = new WindowManager.PointOcclusionInfo
        {
            IsTarget = false,
            ActualWindowId = 123456,
            ActualProcessName = "xvsrd.exe",
            ActualClassName = "SenseCurtainWnd",
            IsScreenCurtain = true
        };

        string msg = ComputerUseService.BuildScreenCurtainBlockedMessage(hit, "click", hasElementIndex: false);
        Assert.Contains("xvsrd.exe", msg);
        Assert.Contains("NOT a transparent overlay", msg);
        Assert.Contains("Ctrl+Alt+\\", msg);
        Assert.Contains("element_index", msg);
        Assert.Contains("ego-browser", msg);
    }
}
