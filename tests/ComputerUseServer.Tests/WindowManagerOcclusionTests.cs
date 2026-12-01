using System.Reflection;
using Xunit;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer.Tests;

public class WindowManagerOcclusionTests
{
    [Fact]
    public void ChromeWidgetWin1IsNotInPopupClassesAndRequiresTransientPopupStyle()
    {
        var popupClassesField = typeof(WindowManager).GetField("PopupClasses", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(popupClassesField);
        var popupClasses = Assert.IsType<HashSet<string>>(popupClassesField!.GetValue(null));

        // Chrome_WidgetWin_1 MUST NOT be blindly classified as a popup class (it is used by main Chrome/Edge/Electron windows).
        Assert.DoesNotContain("Chrome_WidgetWin_1", popupClasses);
        Assert.Contains("#32768", popupClasses);
        Assert.Contains("Chrome_WidgetWin_2", popupClasses);

        // Main Chrome/Edge/VS Code top-level windows must NOT be classified as transient popups
        Assert.False(WindowManager.IsPopupWindowStyle("Chrome_WidgetWin_1", WS_CAPTION | WS_THICKFRAME, WS_EX_APPWINDOW, "Google Chrome"));
        Assert.False(WindowManager.IsPopupWindowStyle("Chrome_WidgetWin_1", WS_POPUP, 0L, "Visual Studio Code"));
        Assert.False(WindowManager.IsPopupWindowStyle("Chrome_WidgetWin_1", WS_CAPTION, WS_EX_TOOLWINDOW, ""));

        // Genuine untitled Chromium transient dropdowns/menus ARE classified as popups
        Assert.True(WindowManager.IsPopupWindowStyle("Chrome_WidgetWin_1", WS_POPUP, WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, ""));
        Assert.True(WindowManager.IsPopupWindowStyle("Chrome_WidgetWin_1", 0L, WS_EX_NOACTIVATE, "   "));

        // Dedicated popup window classes remain recognized
        Assert.True(WindowManager.IsPopupWindowStyle("#32768", 0L, 0L, ""));
        Assert.True(WindowManager.IsPopupWindowStyle("Chrome_WidgetWin_2", 0L, 0L, ""));
    }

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
    public void IsScreenCurtainCandidateRequiresTopmostCaptionlessFullscreenWindow()
    {
        // Reject normal maximized Sense Reader UI window with WS_CAPTION (even if topmost!)
        Assert.False(WindowManager.IsScreenCurtainCandidate(
            "xvsrd.exe", 1920, 1080, 1920, 1080,
            isClickThrough: false, exStyle: WS_EX_TOPMOST, style: WS_CAPTION));

        // Reject normal maximized Sense Reader window without WS_EX_TOPMOST
        Assert.False(WindowManager.IsScreenCurtainCandidate(
            "xvsrd.exe", 1920, 1080, 1920, 1080,
            isClickThrough: false, exStyle: 0L, style: WS_POPUP));

        // Reject non-SenseReader topmost captionless fullscreen window (e.g., borderless fullscreen game/browser)
        Assert.False(WindowManager.IsScreenCurtainCandidate(
            "chrome.exe", 1920, 1080, 1920, 1080,
            isClickThrough: false, exStyle: WS_EX_TOPMOST, style: WS_POPUP));

        // Accept topmost captionless fullscreen Sense Reader curtain covering target monitor
        Assert.True(WindowManager.IsScreenCurtainCandidate(
            "xvsrd.exe", 1920, 1080, 1920, 1080,
            isClickThrough: false, exStyle: WS_EX_TOPMOST, style: WS_POPUP));

        // Accept multi-monitor curtain spanning the virtual screen even when individual monitor dims differ
        Assert.True(WindowManager.IsScreenCurtainCandidate(
            "xvsrdwow64.exe", 3840, 1080, 2560, 1440,
            isClickThrough: false, exStyle: WS_EX_TOPMOST, style: WS_POPUP,
            virtualWidth: 3840, virtualHeight: 1080));
    }

    [Theory]
    [InlineData("[vision]\n[[screenCurtain]]\nenabled = True\n", true)]
    [InlineData("[vision]\r\n[[screenCurtain]]\r\nenabled = 1\r\n", true)]
    [InlineData("[vision]\n[[screenCurtain]]\nenabled = False\n", false)]
    [InlineData("[other]\n[[screenCurtain]]\nenabled = True\n", false)]
    [InlineData("[vision]\n[[screenCurtain]]\n# enabled = True\n", false)]
    [InlineData("[vision]\n[[otherSub]]\nenabled = True\n[[screenCurtain]]\nenabled = False\n", false)]
    public void ParseNvdaScreenCurtainEnabledParsesIniAccurately(string iniContent, bool expected)
    {
        Assert.Equal(expected, WindowManager.ParseNvdaScreenCurtainEnabled(iniContent));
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
