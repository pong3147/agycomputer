using System.Text.Json.Serialization;
using Interop.UIAutomationClient;

namespace ComputerUseServer;

public sealed class WindowInfo
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("app")] public string App { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("isMinimized")] public bool IsMinimized { get; set; }
    [JsonPropertyName("isForeground")] public bool IsForeground { get; set; }
    [JsonPropertyName("ownerWindowId")] public long? OwnerWindowId { get; set; }
    [JsonPropertyName("isElevated")] public bool IsElevated { get; set; }
    [JsonPropertyName("isSystemOverlay")] public bool IsSystemOverlay { get; set; }
}

public sealed class AppInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("isRunning")] public bool IsRunning { get; set; }
    [JsonPropertyName("source")] public string Source { get; set; } = "running";
    [JsonPropertyName("windows")] public List<WindowInfo> Windows { get; set; } = new();
}

public sealed class ScreenshotInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("windowId")] public long WindowId { get; set; }
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("physicalWidth")] public int PhysicalWidth { get; set; }
    [JsonPropertyName("physicalHeight")] public int PhysicalHeight { get; set; }
    [JsonPropertyName("originX")] public int OriginX { get; set; }
    [JsonPropertyName("originY")] public int OriginY { get; set; }
    [JsonPropertyName("scaleX")] public double ScaleX { get; set; } = 1.0;
    [JsonPropertyName("scaleY")] public double ScaleY { get; set; } = 1.0;
    [JsonPropertyName("zIndex")] public int ZIndex { get; set; }
    [JsonPropertyName("captureMethod")] public string CaptureMethod { get; set; } = "";
    [JsonPropertyName("isPopup")] public bool IsPopup { get; set; }
    [JsonPropertyName("format")] public string Format { get; set; } = "png";
    [JsonPropertyName("warnings")] public List<string>? Warnings { get; set; }
    [JsonPropertyName("occludedFallback")] public bool OccludedFallback { get; set; }
    [JsonPropertyName("screenCurtainActive")] public bool ScreenCurtainActive { get; set; }
    [JsonIgnore] public byte[]? ImageBytes { get; set; }
    [JsonIgnore] public byte[]? LosslessPngBytes { get; set; }
    [JsonIgnore] public string MimeType { get; set; } = "image/png";
}

public sealed class AccessibilityInfo
{
    [JsonPropertyName("tree")] public string Tree { get; set; } = "";
    [JsonPropertyName("elementCount")] public int ElementCount { get; set; }
    [JsonPropertyName("truncated")] public bool Truncated { get; set; }
    [JsonPropertyName("focusedElement")] public string? FocusedElement { get; set; }
    [JsonPropertyName("focusedElementIndex")] public int? FocusedElementIndex { get; set; }
    [JsonPropertyName("selectedElements")] public List<string>? SelectedElements { get; set; }
    [JsonPropertyName("selectedText")] public string? SelectedText { get; set; }
    [JsonPropertyName("documentText")] public string? DocumentText { get; set; }
}

public sealed class OcrLineInfo
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
    [JsonPropertyName("coordinateSpace")] public string? CoordinateSpace { get; set; }
    [JsonPropertyName("screenshotId")] public string? ScreenshotId { get; set; }
}

public sealed class ScreenCurtainInfo
{
    [JsonPropertyName("active")] public bool Active { get; set; }
    [JsonPropertyName("provider")] public string Provider { get; set; } = "";
    [JsonPropertyName("process")] public string Process { get; set; } = "";
    [JsonPropertyName("windowId")] public long WindowId { get; set; }
    [JsonPropertyName("className")] public string ClassName { get; set; } = "";
    [JsonPropertyName("blocksMouseClicks")] public bool BlocksMouseClicks { get; set; }
    [JsonPropertyName("toggleShortcut")] public string ToggleShortcut { get; set; } = "";
    [JsonPropertyName("statusShortcut")] public string? StatusShortcut { get; set; }
}

public sealed class WindowStateResult
{
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("observationId")] public string ObservationId { get; set; } = "";
    [JsonPropertyName("window")] public WindowInfo? Window { get; set; }
    [JsonPropertyName("accessibility")] public AccessibilityInfo? Accessibility { get; set; }
    [JsonPropertyName("screenshots")] public List<ScreenshotInfo> Screenshots { get; set; } = new();
    [JsonPropertyName("ocr")] public List<OcrLineInfo>? Ocr { get; set; }
    [JsonPropertyName("ocrLanguage")] public string? OcrLanguage { get; set; }
    [JsonPropertyName("imeState")] public ImeStateInfo? ImeState { get; set; }
    [JsonPropertyName("screenCurtain")] public ScreenCurtainInfo? ScreenCurtain { get; set; }
    [JsonPropertyName("warnings")] public List<string>? Warnings { get; set; }
}

public sealed class MonitorInfoDto
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("isPrimary")] public bool IsPrimary { get; set; }
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
}

public sealed class CachedElement
{
    public int Index { get; set; }
    public int ControlTypeId { get; set; }
    public string ControlType { get; set; } = "";
    public string Name { get; set; } = "";
    public string AutomationId { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string AriaRole { get; set; } = "";
    public int ScreenX { get; set; }
    public int ScreenY { get; set; }
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public int RelX { get; set; }
    public int RelY { get; set; }
    public int RelWidth { get; set; }
    public int RelHeight { get; set; }
    public bool IsEnabled { get; set; }
    public bool HasFocus { get; set; }
    [JsonPropertyName("isPassword")] public bool IsPassword { get; set; }
    [JsonPropertyName("isFocusable")] public bool IsFocusable { get; set; }
    [JsonPropertyName("helpText")] public string? HelpText { get; set; }
    [JsonPropertyName("rangeValue")] public string? RangeValue { get; set; }
    [JsonPropertyName("isOffscreen")] public bool IsOffscreen { get; set; }
    public bool IsReadOnly { get; set; }
    public string? LocalizedControlType { get; set; }
    public int LiveSetting { get; set; }
    public bool IsDialog { get; set; }
    public List<string> Actions { get; set; } = new();
    public IUIAutomationElement? Element { get; set; }
    public int[]? RuntimeId { get; set; }
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class CachedScreenshot
{
    public string Id { get; set; } = "";
    public long WindowId { get; set; }
    public string? FilePath { get; set; }
    public int OriginX { get; set; }
    public int OriginY { get; set; }
    public int? WindowOriginX { get; set; }
    public int? WindowOriginY { get; set; }
    public int PhysicalWidth { get; set; }
    public int PhysicalHeight { get; set; }
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public int ImageWidth { get; set; }
    public int ImageHeight { get; set; }
    public double ScaleX { get; set; } = 1.0;
    public double ScaleY { get; set; } = 1.0;
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public string CaptureMethod { get; set; } = "";
    [JsonIgnore] public BgraFrame? BaselineFrame { get; set; }
    [JsonIgnore] public byte[]? EncodedBytes { get; set; }
    [JsonIgnore] public string? PendingFilePath { get; set; }
    [JsonIgnore] public string MimeType { get; set; } = "image/png";

    public (int ScreenX, int ScreenY) ToScreenPoint(double imgX, double imgY)
    {
        int sx = OriginX + (int)Math.Round(imgX * ScaleX);
        int sy = OriginY + (int)Math.Round(imgY * ScaleY);
        return (sx, sy);
    }
}

public sealed class UiaTargetSelector
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("role")] public string? Role { get; set; }
    [JsonPropertyName("automationId")] public string? AutomationId { get; set; }

    public bool HasAnyCriterion =>
        !string.IsNullOrEmpty(Name) ||
        !string.IsNullOrEmpty(Role) ||
        !string.IsNullOrEmpty(AutomationId);

    public string Describe()
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrEmpty(Role)) parts.Add($"role='{Role}'");
        if (!string.IsNullOrEmpty(Name)) parts.Add($"name='{Name}'");
        if (!string.IsNullOrEmpty(AutomationId)) parts.Add($"automationId='{AutomationId}'");
        return "{" + string.Join(", ", parts) + "}";
    }
}

public sealed class ElementBoundsDto
{
    [JsonPropertyName("x")] public int X { get; set; }
    [JsonPropertyName("y")] public int Y { get; set; }
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
}

public sealed class ElementSummaryDto
{
    [JsonPropertyName("index")] public int? Index { get; set; }
    [JsonPropertyName("role")] public string Role { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("automationId")] public string AutomationId { get; set; } = "";
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("focused")] public bool Focused { get; set; }
    [JsonPropertyName("password")] public bool Password { get; set; }
    [JsonPropertyName("offscreen")] public bool Offscreen { get; set; }
    [JsonPropertyName("bounds")] public ElementBoundsDto Bounds { get; set; } = new();
    [JsonPropertyName("actions")] public List<string> Actions { get; set; } = new();
    [JsonPropertyName("value")] public string? Value { get; set; }
}

public sealed class ReadPixelsResult
{
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("windowId")] public long WindowId { get; set; }
    [JsonPropertyName("colors")] public int[] Colors { get; set; } = Array.Empty<int>();
    [JsonPropertyName("hexColors")] public string[] HexColors { get; set; } = Array.Empty<string>();
    [JsonPropertyName("serial")] public long Serial { get; set; }
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("screenshotId")] public string? ScreenshotId { get; set; }
}

public sealed class WaitForChangeResult
{
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("changed")] public bool Changed { get; set; }
    [JsonPropertyName("resized")] public bool Resized { get; set; }
    [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; set; }
    [JsonPropertyName("window")] public WindowInfo? Window { get; set; }
    [JsonPropertyName("changedRegion")] public ElementBoundsDto? ChangedRegion { get; set; }
    [JsonPropertyName("screenshot")] public ScreenshotInfo? Screenshot { get; set; }
    [JsonPropertyName("screenCurtain")] public ScreenCurtainInfo? ScreenCurtain { get; set; }
    [JsonPropertyName("warnings")] public List<string>? Warnings { get; set; }
}

public sealed class WaitForElementResult
{
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("matched")] public bool Matched { get; set; }
    [JsonPropertyName("state")] public string State { get; set; } = "visible";
    [JsonPropertyName("elapsedMs")] public long ElapsedMs { get; set; }
    [JsonPropertyName("element")] public ElementSummaryDto? Element { get; set; }
    [JsonPropertyName("truncated")] public bool Truncated { get; set; }
}

public sealed class WindowObservation
{
    public string ObservationId { get; set; } = "";
    public long WindowId { get; set; }
    public int Pid { get; set; }
    public string ClassName { get; set; } = "";
    public int WindowOriginX { get; set; }
    public int WindowOriginY { get; set; }
    public Dictionary<int, CachedElement> Elements { get; set; } = new();
    public List<string> ScreenshotIds { get; set; } = new();
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ElementsCapturedAtUtc { get; set; }
}
