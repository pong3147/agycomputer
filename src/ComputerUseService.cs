using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using static ComputerUseServer.NativeMethods;

namespace ComputerUseServer;

public sealed class ActionResult
{
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("details")] public Dictionary<string, object?> Details { get; set; } = new();
    [JsonPropertyName("postActionSummary")] public Dictionary<string, object?>? PostActionSummary { get; set; }
    [JsonPropertyName("refreshedState")] public WindowStateResult? RefreshedState { get; set; }
}

public sealed class SequenceExecutionException : InvalidOperationException
{
    public int StepsExecuted { get; }
    public int FailedStepIndex { get; }

    public SequenceExecutionException(int stepsExecuted, int failedStepIndex, string message, Exception? inner = null)
        : base($"Sequence failed at step {failedStepIndex} (stepsExecuted={stepsExecuted}): {message}", inner)
    {
        StepsExecuted = stepsExecuted;
        FailedStepIndex = failedStepIndex;
    }
}

public sealed class ComputerUseService : IDisposable
{
    internal const int MaxSequenceSteps = 200;
    internal const int MaxSequenceTotalDurationMs = 60_000;
    internal const int MaxPressKeyTotalDurationMs = 60_000;

    private int _disposed;

    public WindowManager Windows { get; }
    public ScreenCapture Capture { get; }
    public UiaEngine Uia { get; } = new();
    public InputEngine Input { get; } = new();
    public SessionState State { get; } = new();

    public ComputerUseService()
    {
        Windows = new WindowManager();
        Capture = new ScreenCapture(Windows);
    }

    public void EnsureDesktopUnlocked()
    {
        if (Windows.IsDesktopLocked())
            throw new InvalidOperationException("Windows desktop is currently locked (LockApp). Ask the user to unlock the desktop before continuing.");
    }

    private static void AddUniqueWarning(List<string> warnings, string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string trimmed = message.Trim();
        if (!warnings.Any(w => string.Equals(w, trimmed, StringComparison.OrdinalIgnoreCase)))
            warnings.Add(trimmed);
    }

    private void EnsureTargetNotHigherPrivilege(WindowInfo win, string action)
    {
        if (WindowManager.IsTargetHigherPrivilege(win.Pid))
        {
            throw new InvalidOperationException(
                $"UIPI_ELEVATED_TARGET: Cannot send OS input ({action}) to elevated window {win.Id} ('{win.Title}', pid={win.Pid}, app='{win.DisplayName}'). " +
                "The target application runs with higher privileges (Administrator/UIPI) than ComputerUseServer. " +
                "Non-intrusive observation (computer_get_window_state / UIA / WGC) may still work; ask the user to act directly or run with matching elevation.");
        }
    }

    private void EnsureForegroundNotHigherPrivilegeIfUntargeted(string action)
    {
        try
        {
            var fg = Windows.GetForegroundWindowInfo();
            EnsureTargetNotHigherPrivilege(fg, action);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("UIPI_ELEVATED_TARGET", StringComparison.Ordinal))
        {
            throw;
        }
        catch
        {
            // No active foreground window; let caller proceed or fail cleanly.
        }
    }

    private WindowInfo ActivateAndVerifyForeground(long windowId, string action)
    {
        var target = Windows.GetWindow(windowId);
        EnsureTargetNotHigherPrivilege(target, action);

        var act = Windows.ActivateWindow(windowId);
        if (!act.IsForeground || !Windows.IsForegroundWindow(windowId))
        {
            string fgDesc = "none";
            try
            {
                var fg = Windows.GetForegroundWindowInfo();
                fgDesc = $"id={fg.Id}, title='{fg.Title}', app='{fg.DisplayName}', elevated={fg.IsElevated}";
            }
            catch { }

            throw new InvalidOperationException(
                $"Failed to activate target window {windowId} ('{act.Title}') before {action} " +
                $"(actual foreground: {fgDesc}). Refusing to send input to the wrong window. " +
                "Inspect modals, elevated windows, or foreground locks and retry.");
        }
        return act;
    }

    private void ValidateObservationWindowMatch(WindowObservation obs, WindowInfo liveWin)
    {
        if (obs.Pid > 0 && liveWin.Pid > 0 && obs.Pid != liveWin.Pid)
        {
            throw new InvalidOperationException(
                $"Stale observation for window {liveWin.Id}: window handle was reused by a different process (cached pid={obs.Pid}, live pid={liveWin.Pid}). " +
                "Call computer_get_window_state to re-observe.");
        }

        if (!string.IsNullOrWhiteSpace(obs.ClassName))
        {
            string liveCls = WindowManager.GetWindowClassName(new IntPtr(liveWin.Id));
            if (!string.IsNullOrWhiteSpace(liveCls) &&
                !string.Equals(obs.ClassName, liveCls, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Stale observation for window {liveWin.Id}: window handle class changed ('{obs.ClassName}' -> '{liveCls}'). " +
                    "Call computer_get_window_state to re-observe.");
            }
        }
    }

    internal static void ValidateScreenshotBoundsNotStale(CachedScreenshot ss, WindowInfo live)
    {
        const int TolerancePx = 4;

        if (ss.WindowId == 0 || ss.WindowWidth <= 0 || ss.WindowHeight <= 0)
            return;

        if (live.IsMinimized)
        {
            throw new InvalidOperationException(
                $"Stale screenshot_id '{ss.Id}': window {ss.WindowId} ('{live.Title}') is now minimized. " +
                "Restore it with computer_activate_window and re-capture with computer_get_window_state before using screenshot coordinates.");
        }

        bool resized = Math.Abs(live.Width - ss.WindowWidth) > TolerancePx ||
                       Math.Abs(live.Height - ss.WindowHeight) > TolerancePx;

        int? expectedOriginX = ss.WindowOriginX;
        int? expectedOriginY = ss.WindowOriginY;
        if (!expectedOriginX.HasValue || !expectedOriginY.HasValue)
        {
            // When WindowOriginX/Y were not recorded separately, compare OriginX/Y only for full-window
            // captures so cropped region screenshots (where OriginX/Y carry the crop offset) never false-positive.
            bool isFullWindowCapture = Math.Abs(ss.PhysicalWidth - ss.WindowWidth) <= TolerancePx &&
                                       Math.Abs(ss.PhysicalHeight - ss.WindowHeight) <= TolerancePx;
            if (isFullWindowCapture)
            {
                expectedOriginX = ss.OriginX;
                expectedOriginY = ss.OriginY;
            }
        }

        bool moved = expectedOriginX.HasValue && expectedOriginY.HasValue &&
                     (Math.Abs(live.X - expectedOriginX.Value) > TolerancePx ||
                      Math.Abs(live.Y - expectedOriginY.Value) > TolerancePx);

        if (moved || resized)
        {
            string changeKind = (moved, resized) switch
            {
                (true, true) => "moved and resized",
                (true, false) => "moved",
                _ => "resized"
            };
            string expectedPos = expectedOriginX.HasValue && expectedOriginY.HasValue
                ? $"({expectedOriginX.Value},{expectedOriginY.Value}) "
                : "";
            throw new InvalidOperationException(
                $"Stale screenshot_id '{ss.Id}': window {ss.WindowId} ('{live.Title}') {changeKind} since capture " +
                $"(captured {expectedPos}{ss.WindowWidth}x{ss.WindowHeight}, live ({live.X},{live.Y}) {live.Width}x{live.Height}). " +
                "Re-capture with computer_get_window_state or computer_inspect_region before using screenshot coordinates.");
        }
    }

    private void ValidateCachedScreenshotNotStale(CachedScreenshot ss)
    {
        if (ss.WindowId == 0 || ss.WindowWidth <= 0 || ss.WindowHeight <= 0)
            return;

        var live = Windows.GetWindow(ss.WindowId);
        ValidateScreenshotBoundsNotStale(ss, live);
    }

    private bool IsOwnedOrTransientPopupOf(long candidatePopupId, long ownerWindowId)
    {
        if (candidatePopupId == 0 || ownerWindowId == 0) return false;
        if (candidatePopupId == ownerWindowId) return false;

        IntPtr popHwnd = new(candidatePopupId);
        IntPtr ownerHwnd = new(ownerWindowId);
        if (!IsWindow(popHwnd)) return false;

        if (NativeMethods.GetWindow(popHwnd, GW_OWNER) == ownerHwnd)
            return true;
        if (GetAncestor(popHwnd, GA_ROOTOWNER) == ownerHwnd)
            return true;

        try
        {
            var ownerWin = Windows.GetWindow(ownerWindowId);
            var popups = Windows.FindOwnedPopups(ownerWin);
            return popups.Any(p => p.Id == candidatePopupId);
        }
        catch
        {
            return false;
        }
    }

    private Dictionary<string, object?>? BuildPostActionSummary(
        IntPtr beforeFgHwnd,
        long? targetWindowId,
        WindowStateResult? refreshedState)
    {
        try
        {
            IntPtr afterFg = GetForegroundWindow();
            long afterId = afterFg.ToInt64();
            long beforeId = beforeFgHwnd.ToInt64();
            long referenceId = targetWindowId.HasValue && targetWindowId.Value != 0 ? targetWindowId.Value : beforeId;

            Dictionary<string, object?>? activeWinSummary = null;
            bool newDialogDetected = false;

            if (afterFg != IntPtr.Zero && IsWindow(afterFg))
            {
                string afterTitle = WindowManager.GetWindowTitle(afterFg);
                string afterCls = WindowManager.GetWindowClassName(afterFg);
                var afterInfo = Windows.BuildWindowInfo(afterFg, afterFg);

                activeWinSummary = new Dictionary<string, object?>
                {
                    ["id"] = afterId,
                    ["title"] = afterInfo?.Title ?? afterTitle,
                    ["app"] = afterInfo?.DisplayName ?? afterInfo?.App ?? "",
                    ["className"] = afterCls,
                    ["isElevated"] = afterInfo?.IsElevated ?? false
                };

                if (afterId != referenceId && afterId != beforeId)
                {
                    bool isStandardDialog = afterCls.Equals("#32770", StringComparison.OrdinalIgnoreCase);
                    bool ownedByTarget = targetWindowId.HasValue && targetWindowId.Value != 0 &&
                                         IsOwnedOrTransientPopupOf(afterId, targetWindowId.Value);
                    newDialogDetected = isStandardDialog || ownedByTarget || afterInfo?.OwnerWindowId != null;
                }
            }

            var summary = new Dictionary<string, object?>
            {
                ["activeWindow"] = activeWinSummary,
                ["foregroundChanged"] = afterId != beforeId,
                ["newDialogDetected"] = newDialogDetected
            };

            if (refreshedState?.Accessibility?.FocusedElement != null)
            {
                summary["focusedElement"] = refreshedState.Accessibility.FocusedElement;
                if (refreshedState.Accessibility.FocusedElementIndex.HasValue)
                    summary["focusedElementIndex"] = refreshedState.Accessibility.FocusedElementIndex.Value;
            }

            return summary;
        }
        catch
        {
            return null;
        }
    }

    private bool TryRestorePreviousFocus(IntPtr priorFgHwnd, long? actedWindowId)
    {
        if (priorFgHwnd == IntPtr.Zero || !IsWindow(priorFgHwnd))
            return false;

        long priorId = priorFgHwnd.ToInt64();
        if (Windows.IsForegroundWindow(priorId))
            return true;

        try
        {
            var restored = Windows.ActivateWindow(priorId);
            return restored.IsForeground;
        }
        catch
        {
            return false;
        }
    }

    private void NotifyWgcInput(long? windowId)
    {
        IntPtr hwnd = windowId.HasValue && windowId.Value != 0
            ? new IntPtr(windowId.Value)
            : GetForegroundWindow();
        if (hwnd != IntPtr.Zero)
            Capture.NotifyWindowInput(hwnd);
    }

    private async Task<(CachedElement Element, Action Release)> ResolveSingleTargetElementAsync(
        WindowInfo win,
        UiaTargetSelector target,
        string operation,
        CancellationToken ct)
    {
        if (target == null || !target.HasAnyCriterion)
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                operation,
                "none",
                "target selector requires at least one non-empty field: name, role, or automationId.");
        }

        var (matches, truncated) = await Task.Run(
            () => Uia.FindElementsByTarget(win, target, visibleOnly: true, ct: ct),
            ct).ConfigureAwait(false);

        if (matches.Count == 1)
        {
            var single = matches[0].Element;
            return (single, () => UiaEngine.ReleaseElements(new[] { single }));
        }

        try
        {
            if (matches.Count == 0)
            {
                if (truncated)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.NotReady,
                        operation,
                        "none",
                        $"UIA search for target {target.Describe()} in window {win.Id} was truncated before finding a match.");
                }
                throw new ComputerUseException(
                    ComputerUseErrorCodes.NotFound,
                    operation,
                    "none",
                    $"No visible element matched target {target.Describe()} in window {win.Id} ('{win.Title}').");
            }

            string sample = string.Join(", ", matches.Take(3).Select(m =>
                $"{m.Element.ControlType} \"{m.Element.Name}\"" +
                (string.IsNullOrEmpty(m.Element.AutomationId) ? "" : $" #{m.Element.AutomationId}")));
            throw new ComputerUseException(
                ComputerUseErrorCodes.Ambiguous,
                operation,
                "none",
                $"Target {target.Describe()} matched {matches.Count} visible elements in window {win.Id} ({sample}). Refine target or use element_index.");
        }
        finally
        {
            UiaEngine.ReleaseElements(matches.Select(m => m.Element));
        }
    }

    public async Task<WindowStateResult> GetWindowStateAsync(
        long? windowId = null,
        bool includeScreenshot = true,
        bool includeText = true,
        bool includeOcr = false,
        bool annotate = false,
        int maxElements = UiaEngine.DefaultMaxElements,
        int maxWidth = ScreenCapture.DefaultWindowMaxWidth,
        bool includePopups = true,
        bool preferWgc = true,
        string? format = null,
        int quality = 85,
        CancellationToken ct = default,
        string? ocrLanguage = null,
        bool includeBounds = false,
        PixelRect? cropRegion = null,
        bool persistToDisk = true)
    {
        ct.ThrowIfCancellationRequested();
        State.PruneClosedWindows();

        var warnings = new List<string>();
        if (Windows.IsDesktopLocked())
            AddUniqueWarning(warnings, "Windows desktop appears locked; screenshots may fail until unlocked.");

        var win = windowId.HasValue
            ? Windows.GetWindow(windowId.Value)
            : Windows.GetForegroundWindowInfo();

        var curtain = Windows.DetectScreenCurtain(win.Id);
        if (curtain != null)
        {
            if (curtain.BlocksMouseClicks)
            {
                AddUniqueWarning(
                    warnings,
                    $"{curtain.Provider} Screen Curtain ({curtain.Process}, hwnd={curtain.WindowId}) is active. " +
                    "This is a privacy display blackout (NOT a transparent overlay) that intentionally blocks physical mouse clicks. " +
                    "WGC/PrintWindow capture, UIA semantic actions (computer_click with element_index, computer_secondary_action, computer_set_value), and keyboard input still work privately. " +
                    $"Never disable Screen Curtain ({curtain.ToggleShortcut}) without explicit user permission.");
            }
            else
            {
                AddUniqueWarning(
                    warnings,
                    $"{curtain.Provider} Screen Curtain ({curtain.Process}) is active via {curtain.ClassName}. " +
                    "Do not rely on full-desktop CopyFromScreen; prefer WGC/PrintWindow window capture and UIA semantic actions. " +
                    $"Never disable Screen Curtain ({curtain.ToggleShortcut}) without explicit user permission.");
            }
        }

        string obsId = State.NextObservationId();
        var obs = new WindowObservation
        {
            ObservationId = obsId,
            WindowId = win.Id,
            Pid = win.Pid,
            ClassName = WindowManager.GetWindowClassName(new IntPtr(win.Id)),
            WindowOriginX = win.X,
            WindowOriginY = win.Y,
            CapturedAtUtc = DateTime.UtcNow
        };

        bool obsSaved = false;
        try
        {
            AccessibilityInfo? a11yInfo = null;
            bool uiaCaptured = includeText || annotate;
            var screenshots = new List<ScreenshotInfo>();
            var cachedShots = new List<CachedScreenshot>();
            bool runParallelUiaAndCapture = uiaCaptured && includeScreenshot && !win.IsMinimized && !annotate;

            if (runParallelUiaAndCapture)
            {
                var uiaTask = Task.Run(
                    () => Uia.CaptureWindowAccessibility(win, Math.Clamp(maxElements, 20, 1000), ct: ct, includeBounds: includeBounds),
                    ct);
                var captureTask = Capture.CaptureWindowAsync(
                    win, State, maxWidth: maxWidth, zIndex: 0, isPopup: false,
                    annotateElements: null, outputPath: null, preferWgc: preferWgc,
                    format: format, quality: quality, preserveLosslessForOcr: includeOcr,
                    ct: ct, screenCurtainActive: curtain != null, allowOccludedScreenFallback: false,
                    cropRegion: cropRegion, persistToDisk: persistToDisk);

                try
                {
                    await Task.WhenAll(uiaTask, captureTask).ConfigureAwait(false);
                }
                catch
                {
                    // Ensure any UIA COM elements produced before a sibling failure are attached to obs so finally releases them.
                    if (uiaTask.IsCompletedSuccessfully)
                    {
                        obs.Elements = uiaTask.Result.Item2;
                        obs.ElementsCapturedAtUtc = obs.CapturedAtUtc;
                    }
                    throw;
                }

                var (info, elemMap) = uiaTask.Result;
                obs.Elements = elemMap;
                obs.ElementsCapturedAtUtc = obs.CapturedAtUtc;
                if (includeText)
                    a11yInfo = info;

                var (mainShot, mainCached) = captureTask.Result;
                if (mainShot != null && mainCached != null)
                {
                    screenshots.Add(mainShot);
                    cachedShots.Add(mainCached);
                    obs.ScreenshotIds.Add(mainShot.Id);
                    if (mainShot.Warnings != null)
                    {
                        foreach (var w in mainShot.Warnings) AddUniqueWarning(warnings, w);
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(Capture.LastCaptureWarning))
                        AddUniqueWarning(warnings, Capture.LastCaptureWarning);
                    else
                        AddUniqueWarning(warnings, $"Failed to capture screenshot for window {win.Id}.");
                }
            }
            else if (uiaCaptured)
            {
                var (info, elemMap) = await Task.Run(
                    () => Uia.CaptureWindowAccessibility(win, Math.Clamp(maxElements, 20, 1000), ct: ct, includeBounds: includeBounds),
                    ct).ConfigureAwait(false);
                obs.Elements = elemMap;
                obs.ElementsCapturedAtUtc = obs.CapturedAtUtc;
                if (includeText)
                    a11yInfo = info;
            }

            if (includeScreenshot)
            {
                if (win.IsMinimized)
                {
                    AddUniqueWarning(
                        warnings,
                        $"Window {win.Id} ('{win.Title}') is minimized. Call computer_activate_window first to restore it before capturing a screenshot.");
                }
                else
                {
                    if (!runParallelUiaAndCapture)
                    {
                        var annotateList = annotate ? obs.Elements.Values.ToList() : null;
                        var (mainShot, mainCached) = await Capture.CaptureWindowAsync(
                            win, State, maxWidth: maxWidth, zIndex: 0, isPopup: false,
                            annotateElements: annotateList, outputPath: null, preferWgc: preferWgc,
                            format: format, quality: quality, preserveLosslessForOcr: includeOcr,
                            ct: ct, screenCurtainActive: curtain != null, allowOccludedScreenFallback: false,
                            cropRegion: cropRegion, persistToDisk: persistToDisk).ConfigureAwait(false);

                        if (mainShot != null && mainCached != null)
                        {
                            screenshots.Add(mainShot);
                            cachedShots.Add(mainCached);
                            obs.ScreenshotIds.Add(mainShot.Id);
                            if (mainShot.Warnings != null)
                            {
                                foreach (var w in mainShot.Warnings) AddUniqueWarning(warnings, w);
                            }
                        }
                        else
                        {
                            if (!string.IsNullOrWhiteSpace(Capture.LastCaptureWarning))
                                AddUniqueWarning(warnings, Capture.LastCaptureWarning);
                            else
                                AddUniqueWarning(warnings, $"Failed to capture screenshot for window {win.Id}.");
                        }
                    }

                    if (includePopups)
                    {
                        var popups = Windows.FindOwnedPopups(win).Take(3).ToList();
                        int z = 1;
                        // Under Screen Curtain, do NOT disable WGC for popups because Tier-3 CopyFromScreen is blocked.
                        bool popupPreferWgc = curtain != null;
                        foreach (var p in popups)
                        {
                            ct.ThrowIfCancellationRequested();
                            var (popShot, popCached) = await Capture.CaptureWindowAsync(
                                p, State, maxWidth: maxWidth, zIndex: z++, isPopup: true,
                                annotateElements: null, outputPath: null, preferWgc: popupPreferWgc,
                                format: format, quality: quality, preserveLosslessForOcr: false,
                                ct: ct, screenCurtainActive: curtain != null, allowOccludedScreenFallback: false,
                                persistToDisk: persistToDisk).ConfigureAwait(false);
                            if (popShot != null && popCached != null)
                            {
                                screenshots.Add(popShot);
                                cachedShots.Add(popCached);
                                obs.ScreenshotIds.Add(popShot.Id);
                                if (popShot.Warnings != null)
                                {
                                    foreach (var w in popShot.Warnings) AddUniqueWarning(warnings, w);
                                }
                            }
                            else if (!string.IsNullOrWhiteSpace(Capture.LastCaptureWarning))
                            {
                                AddUniqueWarning(warnings, $"Popup {p.Id}: {Capture.LastCaptureWarning}");
                            }
                        }
                    }
                }
            }

            State.SaveObservation(obs, cachedShots, preserveExistingElements: !uiaCaptured);
            obsSaved = true;

            List<OcrLineInfo>? ocrLines = null;
            string? usedOcrLang = null;
            if (includeOcr && screenshots.Count > 0)
            {
                byte[]? ocrBytes = screenshots[0].LosslessPngBytes ?? screenshots[0].ImageBytes;
                if (ocrBytes != null)
                {
                    var ocrRes = await Capture.RunWindowsOcrDetailedAsync(
                        ocrBytes, ocrLanguage, screenshots[0].Id, ct).ConfigureAwait(false);
                    ocrLines = ocrRes.Lines;
                    usedOcrLang = ocrRes.Language;
                    if (!string.IsNullOrWhiteSpace(ocrRes.Warning))
                        AddUniqueWarning(warnings, ocrRes.Warning);
                }
            }

            ImeStateInfo? imeState = null;
            try
            {
                var queriedIme = Input.GetImeState(new IntPtr(win.Id));
                if (queriedIme.Available || !string.IsNullOrWhiteSpace(queriedIme.KeyboardLayout))
                    imeState = queriedIme;
            }
            catch { }

            return new WindowStateResult
            {
                Status = "ok",
                ObservationId = obsId,
                Window = win,
                Accessibility = a11yInfo,
                Screenshots = screenshots,
                Ocr = ocrLines,
                OcrLanguage = usedOcrLang,
                ImeState = imeState,
                ScreenCurtain = curtain,
                Warnings = warnings.Count > 0 ? warnings : null
            };
        }
        finally
        {
            if (!obsSaved)
            {
                SessionState.ReleaseObservationComObjects(obs);
            }
        }
    }

    public async Task<RegionInspectResult> InspectRegionAsync(
        long? windowId = null,
        string? region = null,
        double? x = null,
        double? y = null,
        double? width = null,
        double? height = null,
        double zoom = 2.0,
        bool includeOcr = true,
        bool preferWgc = true,
        string? format = null,
        int quality = 85,
        CancellationToken ct = default,
        string? ocrLanguage = null,
        bool persistToDisk = true)
    {
        ct.ThrowIfCancellationRequested();
        bool locked = Windows.IsDesktopLocked();

        var win = windowId.HasValue
            ? Windows.GetWindow(windowId.Value)
            : Windows.GetForegroundWindowInfo();

        if (win.IsMinimized)
            throw new InvalidOperationException($"Window {win.Id} ('{win.Title}') is minimized. Call computer_activate_window first.");

        var curtain = Windows.DetectScreenCurtain(win.Id);

        var result = await Capture.CaptureRegionAsync(
            win, State, region, x, y, width, height, zoom, includeOcr, preferWgc, format, quality,
            ct: ct, ocrLanguage: ocrLanguage, isOccluded: null,
            screenCurtainActive: curtain != null, allowOccludedScreenFallback: false,
            persistToDisk: persistToDisk).ConfigureAwait(false);

        result.ScreenCurtain ??= curtain;
        result.ScreenCurtainActive = result.ScreenCurtainActive || curtain != null;

        if (locked)
        {
            result.Warnings ??= new List<string>();
            AddUniqueWarning(result.Warnings, "Windows desktop appears locked; captured frames may be stale or blank until unlocked.");
        }

        return result;
    }

    public async Task<ReadPixelsResult> ReadPixelsAsync(
        long? windowId,
        IReadOnlyList<PixelPoint> points,
        string? screenshotId = null,
        long afterSerial = 0,
        int waitMs = 0,
        bool preferWgc = true,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var win = windowId.HasValue
            ? Windows.GetWindow(windowId.Value)
            : Windows.GetForegroundWindowInfo();

        return await Capture.ReadWindowPixelsAsync(
            win, State, points, screenshotId, afterSerial, waitMs, preferWgc, ct).ConfigureAwait(false);
    }

    public async Task<WaitForChangeResult> WaitForChangeAsync(
        long? windowId,
        string afterScreenshotId,
        string? region = null,
        double? x = null,
        double? y = null,
        double? width = null,
        double? height = null,
        int timeoutMs = 5000,
        bool preferWgc = true,
        string? format = null,
        int quality = 85,
        bool throwOnTimeout = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        WindowInfo win;
        if (windowId.HasValue && windowId.Value != 0)
        {
            win = Windows.GetWindow(windowId.Value);
        }
        else if (!string.IsNullOrWhiteSpace(afterScreenshotId) &&
                 State.GetScreenshot(afterScreenshotId) is { WindowId: > 0 } cached)
        {
            win = Windows.GetWindow(cached.WindowId);
        }
        else
        {
            win = Windows.GetForegroundWindowInfo();
        }

        return await Capture.WaitForWindowChangeAsync(
            win, State, afterScreenshotId, region, x, y, width, height,
            timeoutMs, preferWgc, format, quality, throwOnTimeout, ct).ConfigureAwait(false);
    }

    public async Task<WaitForElementResult> WaitForElementAsync(
        long? windowId,
        UiaTargetSelector target,
        string state = "visible",
        int timeoutMs = 5000,
        bool throwOnTimeout = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (target == null || !target.HasAnyCriterion)
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                "wait_for",
                "none",
                "target selector requires at least one non-empty field: name, role, or automationId.");
        }

        string normState = (state ?? "visible").Trim().ToLowerInvariant();
        if (normState is not ("visible" or "enabled" or "gone"))
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                "wait_for",
                "none",
                $"Invalid wait_for state '{state}'. Supported values: 'visible', 'enabled', 'gone'.");
        }

        long resolvedWinId = windowId.HasValue && windowId.Value != 0
            ? windowId.Value
            : Windows.GetForegroundWindowInfo().Id;

        int clampedTimeout = Math.Clamp(timeoutMs, 0, 60000);
        var sw = Stopwatch.StartNew();

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            WindowInfo win;
            try
            {
                win = Windows.GetWindow(resolvedWinId);
            }
            catch (Exception ex)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.NoWindow,
                    "wait_for",
                    "none",
                    $"Target window {resolvedWinId} is no longer available: {ex.Message}",
                    ex);
            }

            if (win.IsMinimized)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.NotReady,
                    "wait_for",
                    "none",
                    $"Window {resolvedWinId} ('{win.Title}') is minimized. Call computer_activate_window first.");
            }

            var (matches, truncated) = await Task.Run(
                () => Uia.FindElementsByTarget(win, target, visibleOnly: true, ct: ct),
                ct).ConfigureAwait(false);

            try
            {
                if (normState == "gone")
                {
                    if (matches.Count == 0)
                    {
                        if (truncated)
                        {
                            throw new ComputerUseException(
                                ComputerUseErrorCodes.NotReady,
                                "wait_for",
                                "none",
                                $"UIA search was truncated while verifying target {target.Describe()} is gone.");
                        }

                        return new WaitForElementResult
                        {
                            Status = "ok",
                            Matched = true,
                            State = normState,
                            ElapsedMs = sw.ElapsedMilliseconds,
                            Element = null,
                            Truncated = false
                        };
                    }
                }
                else
                {
                    if (matches.Count > 1)
                    {
                        string sample = string.Join(", ", matches.Take(3).Select(m => $"{m.Element.ControlType} \"{m.Element.Name}\""));
                        throw new ComputerUseException(
                            ComputerUseErrorCodes.Ambiguous,
                            "wait_for",
                            "none",
                            $"Target {target.Describe()} matched {matches.Count} visible elements ({sample}).");
                    }

                    if (matches.Count == 0 && truncated)
                    {
                        throw new ComputerUseException(
                            ComputerUseErrorCodes.NotReady,
                            "wait_for",
                            "none",
                            $"UIA search was truncated before locating target {target.Describe()}.");
                    }

                    if (matches.Count == 1)
                    {
                        var (el, val) = matches[0];
                        if (normState == "visible" || el.IsEnabled)
                        {
                            string winCls = WindowManager.GetWindowClassName(new IntPtr(win.Id));
                            int? cachedIdx = State.TryFindCachedElementIndexByRuntimeId(win.Id, win.Pid, winCls, el.RuntimeId);
                            return new WaitForElementResult
                            {
                                Status = "ok",
                                Matched = true,
                                State = normState,
                                ElapsedMs = sw.ElapsedMilliseconds,
                                Element = UiaEngine.ToElementSummary(el, val, cachedIdx),
                                Truncated = truncated
                            };
                        }
                    }
                }
            }
            finally
            {
                UiaEngine.ReleaseElements(matches.Select(m => m.Element));
            }

            if (clampedTimeout == 0 || sw.ElapsedMilliseconds >= clampedTimeout)
            {
                if (throwOnTimeout)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.Timeout,
                        "wait_for",
                        "none",
                        $"Timed out after {clampedTimeout}ms waiting for target {target.Describe()} to become '{normState}'.");
                }

                return new WaitForElementResult
                {
                    Status = "timeout",
                    Matched = false,
                    State = normState,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    Element = null,
                    Truncated = truncated
                };
            }

            int delayMs = Math.Min(90, Math.Max(15, clampedTimeout - (int)sw.ElapsedMilliseconds));
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
    }

    public async Task<ActionResult> ClickAsync(
        long? windowId,
        int? elementIndex,
        double? x,
        double? y,
        string? screenshotId,
        string button = "left",
        int clickCount = 1,
        List<string>? modifiers = null,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default,
        bool restoreFocus = false,
        UiaTargetSelector? target = null)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        if (elementIndex.HasValue && target != null)
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                "click",
                "none",
                "Provide either element_index OR target, not both.");
        }

        IntPtr priorFg = GetForegroundWindow();
        int screenX, screenY;
        string targetMode;
        string? elementDesc = null;
        long? effectiveWinId = windowId;
        bool restoreHandled = false;

        try
        {
            if (elementIndex.HasValue || target != null)
            {
                if (!effectiveWinId.HasValue || effectiveWinId.Value == 0)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArgument,
                        "click",
                        "none",
                        "window_id is required when clicking by element_index or target to prevent acting on a different window. " +
                        "Pass the window_id returned by computer_get_window_state or computer_list_windows.");
                }

                var win = Windows.GetWindow(effectiveWinId.Value);
                SessionState.ElementLease? lease = null;
                Action? targetRelease = null;
                CachedElement cached;
                bool isTargetSelector = target != null;

                try
                {
                    if (target != null)
                    {
                        (cached, targetRelease) = await ResolveSingleTargetElementAsync(win, target, "click", ct).ConfigureAwait(false);
                    }
                    else
                    {
                        lease = State.TryAcquireElement(win.Id, elementIndex!.Value, out var acquireErr);
                        if (lease == null)
                            throw new InvalidOperationException(acquireErr ?? "Element not found.");
                        ValidateObservationWindowMatch(lease.Observation, win);
                        cached = lease.Element;
                    }

                    elementDesc = isTargetSelector
                        ? $"target{target!.Describe()} -> {cached.ControlType} \"{cached.Name}\""
                        : $"[{cached.Index}] {cached.ControlType} \"{cached.Name}\"";

                    var curtain = Windows.DetectScreenCurtain(win.Id);
                    bool simpleLeftClick = button.Equals("left", StringComparison.OrdinalIgnoreCase) &&
                                           clickCount == 1 &&
                                           (modifiers == null || modifiers.Count == 0);

                    // Attempt pure UIA semantic activation FIRST (before ActivateWindow or GetElementClickPoint):
                    // preserves screen reader focus, works for offscreen/0x0 UIA controls, and works privately under Screen Curtain!
                    if (simpleLeftClick && Uia.TryActivateElementSemantically(cached, out string uiaOutcome))
                    {
                        NotifyWgcInput(win.Id);
                        var uiaRes = new ActionResult
                        {
                            Action = "click",
                            Details = new Dictionary<string, object?>
                            {
                                ["mode"] = isTargetSelector ? "target_uia_semantic" : "element_index_uia_semantic",
                                ["windowId"] = win.Id,
                                ["element"] = elementDesc,
                                ["uiaOutcome"] = uiaOutcome,
                                ["screenCurtainActive"] = curtain != null
                            }
                        };
                        uiaRes.RefreshedState = await MaybeRefreshAsync(win.Id, refresh, settleMs, ct).ConfigureAwait(false);
                        uiaRes.PostActionSummary = BuildPostActionSummary(priorFg, win.Id, uiaRes.RefreshedState);
                        if (restoreFocus)
                        {
                            uiaRes.Details["focusRestored"] = TryRestorePreviousFocus(priorFg, win.Id);
                            restoreHandled = true;
                        }
                        return uiaRes;
                    }

                    // Semantic UIA was unsupported (or right/double/modifier click requested); physical mouse click is needed.
                    if (curtain != null && curtain.BlocksMouseClicks)
                    {
                        throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(curtain, "click", hasElementIndex: true));
                    }

                    ActivateAndVerifyForeground(win.Id, "click");
                    await Task.Delay(50, ct).ConfigureAwait(false);

                    (screenX, screenY) = Uia.GetElementClickPoint(cached);
                    var occ = await CheckPointOcclusionAsync(win.Id, screenX, screenY, ct).ConfigureAwait(false);

                    if (occ.IsScreenCurtain)
                        throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occ, "click", hasElementIndex: true));
                    if (!occ.IsTarget)
                        throw new InvalidOperationException(BuildOccludedPointMessage(occ, screenX, screenY));

                    targetMode = isTargetSelector ? "target_selector" : "element_index";
                    Input.Click(screenX, screenY, button, clickCount, modifiers, ct);
                    NotifyWgcInput(win.Id);
                }
                finally
                {
                    lease?.Dispose();
                    targetRelease?.Invoke();
                }
            }
            else if (x.HasValue && y.HasValue)
            {
                bool directOwnedPopupClick = false;
                long clickValidationWinId = 0;

                if (!string.IsNullOrWhiteSpace(screenshotId))
                {
                    var ss = State.GetScreenshot(screenshotId)
                        ?? throw new InvalidOperationException($"screenshot_id '{screenshotId}' was not found or has expired. Re-observe with computer_get_window_state.");

                    ResolveScreenshotTargetWindow(ss, ref effectiveWinId, out clickValidationWinId, out directOwnedPopupClick);
                    ValidateCachedScreenshotNotStale(ss);
                    (screenX, screenY) = ss.ToScreenPoint(x.Value, y.Value);
                    targetMode = directOwnedPopupClick ? "owned_popup_screenshot_coord" : "screenshot_coord";
                }
                else if (effectiveWinId.HasValue && effectiveWinId.Value != 0)
                {
                    // Restore minimized windows BEFORE computing window-relative coordinates so (-32000,-32000) is never used!
                    var win = ActivateAndVerifyForeground(effectiveWinId.Value, "click");
                    await Task.Delay(50, ct).ConfigureAwait(false);
                    screenX = win.X + (int)Math.Round(x.Value);
                    screenY = win.Y + (int)Math.Round(y.Value);
                    clickValidationWinId = win.Id;
                    targetMode = "window_relative_coord";
                }
                else
                {
                    screenX = (int)Math.Round(x.Value);
                    screenY = (int)Math.Round(y.Value);
                    targetMode = "screen_coord";
                }

                var curtain = Windows.DetectScreenCurtain(clickValidationWinId != 0 ? clickValidationWinId : effectiveWinId);
                if (curtain != null && curtain.BlocksMouseClicks)
                {
                    throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(curtain, "click", hasElementIndex: false));
                }

                if (directOwnedPopupClick && clickValidationWinId != 0)
                {
                    // Owned popup click: do NOT call ActivateWindow(owner), which dismisses menus/dropdowns!
                    var popWin = Windows.GetWindow(clickValidationWinId);
                    EnsureTargetNotHigherPrivilege(popWin, "click");
                    await EnsurePointNotOccludedAsync(clickValidationWinId, screenX, screenY, "click", ct, allowActivateRetry: false).ConfigureAwait(false);
                }
                else if (effectiveWinId.HasValue && effectiveWinId.Value != 0)
                {
                    if (targetMode != "window_relative_coord")
                    {
                        ActivateAndVerifyForeground(effectiveWinId.Value, "click");
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                    await EnsurePointNotOccludedAsync(effectiveWinId.Value, screenX, screenY, "click", ct).ConfigureAwait(false);
                }
                else
                {
                    EnsureForegroundNotHigherPrivilegeIfUntargeted("click");
                    var occ = Windows.InspectPointOcclusion(0, screenX, screenY);
                    if (occ.IsScreenCurtain)
                        throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occ, "click", hasElementIndex: false));
                    EnsureUntargetedPointNotHigherPrivilege(occ, "click");
                }

                Input.Click(screenX, screenY, button, clickCount, modifiers, ct);
                NotifyWgcInput(effectiveWinId);
            }
            else
            {
                throw new ArgumentException("Provide element_index, target, OR both x and y coordinates.");
            }

            var res = new ActionResult
            {
                Action = "click",
                Details = new Dictionary<string, object?>
                {
                    ["mode"] = targetMode,
                    ["windowId"] = effectiveWinId,
                    ["element"] = elementDesc,
                    ["screenX"] = screenX,
                    ["screenY"] = screenY,
                    ["button"] = button,
                    ["clickCount"] = clickCount
                }
            };

            res.RefreshedState = await MaybeRefreshAsync(effectiveWinId, refresh, settleMs, ct).ConfigureAwait(false);
            res.PostActionSummary = BuildPostActionSummary(priorFg, effectiveWinId, res.RefreshedState);
            if (restoreFocus)
            {
                res.Details["focusRestored"] = TryRestorePreviousFocus(priorFg, effectiveWinId);
                restoreHandled = true;
            }
            return res;
        }
        finally
        {
            if (restoreFocus && !restoreHandled)
                TryRestorePreviousFocus(priorFg, effectiveWinId);
        }
    }

    public async Task<ActionResult> SetValueAsync(
        long windowId,
        int? elementIndex,
        string value,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default,
        bool sensitive = false,
        bool restoreFocus = false,
        UiaTargetSelector? target = null)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        if ((elementIndex.HasValue && target != null) || (!elementIndex.HasValue && target == null))
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                "set_value",
                "none",
                "Provide exactly one of element_index or target for set_value.");
        }

        IntPtr priorFg = GetForegroundWindow();
        var win = Windows.GetWindow(windowId);

        SessionState.ElementLease? lease = null;
        Action? targetRelease = null;
        CachedElement cached;

        bool restoreHandled = false;
        try
        {
            if (target != null)
            {
                (cached, targetRelease) = await ResolveSingleTargetElementAsync(win, target, "set_value", ct).ConfigureAwait(false);
            }
            else
            {
                lease = State.TryAcquireElement(windowId, elementIndex!.Value, out var acquireErr);
                if (lease == null)
                    throw new InvalidOperationException(acquireErr ?? "Element not found.");
                ValidateObservationWindowMatch(lease.Observation, win);
                cached = lease.Element;
            }

            string method;
            // Attempt pure UIA ValuePattern FIRST — without stealing focus or relying on coordinates!
            if (!Uia.TrySetValue(cached, value, out method))
            {
                if (!Uia.IsEditableControl(cached))
                {
                    throw new InvalidOperationException(
                        $"Element [{cached.Index}] ({cached.ControlType} \"{cached.Name}\") is read-only or not an editable text control. " +
                        "Refusing to run Ctrl+A + Backspace fallback.");
                }

                ActivateAndVerifyForeground(windowId, "set_value");
                await Task.Delay(40, ct).ConfigureAwait(false);

                var curtain = Windows.DetectScreenCurtain(windowId);
                bool curtainBlocksMouse = curtain != null && curtain.BlocksMouseClicks;

                if (curtainBlocksMouse)
                {
                    if (!Uia.TryFocusElementAndVerify(cached, out var focusErr))
                    {
                        throw new InvalidOperationException(
                            $"Cannot safely enter text under Screen Curtain: {focusErr ?? "failed to move keyboard focus to target control."} " +
                            "Refusing to send Ctrl+A + Backspace without verified control focus.");
                    }
                    if (!Windows.IsForegroundWindow(windowId))
                    {
                        throw new InvalidOperationException(
                            $"Window {windowId} lost foreground focus before typing under Screen Curtain. Refusing to send Ctrl+A + Backspace.");
                    }

                    string typeMethod = Input.TypeText(value, method: "unicode", clearFirst: true, pressEnter: false, sensitive: sensitive, ct: ct);
                    method = $"focus_and_type_under_screen_curtain({typeMethod})";
                }
                else
                {
                    var (sx, sy) = Uia.GetElementClickPoint(cached);
                    var occ = await CheckPointOcclusionAsync(windowId, sx, sy, ct).ConfigureAwait(false);
                    if (occ.IsScreenCurtain)
                    {
                        if (!Uia.TryFocusElementAndVerify(cached, out var focusErr))
                        {
                            throw new InvalidOperationException(
                                $"Cannot safely enter text under Screen Curtain: {focusErr ?? "failed to move keyboard focus to target control."} " +
                                "Refusing to send Ctrl+A + Backspace without verified control focus.");
                        }
                        if (!Windows.IsForegroundWindow(windowId))
                        {
                            throw new InvalidOperationException(
                                $"Window {windowId} lost foreground focus before typing under Screen Curtain. Refusing to send Ctrl+A + Backspace.");
                        }

                        string typeMethod = Input.TypeText(value, method: "unicode", clearFirst: true, pressEnter: false, sensitive: sensitive, ct: ct);
                        method = $"focus_and_type_under_screen_curtain({typeMethod})";
                    }
                    else
                    {
                        if (!occ.IsTarget)
                            throw new InvalidOperationException(BuildOccludedPointMessage(occ, sx, sy));

                        Input.Click(sx, sy, "left", 1, null, ct);
                        await Task.Delay(60, ct).ConfigureAwait(false);

                        if (!Windows.IsForegroundWindow(windowId))
                        {
                            throw new InvalidOperationException(
                                $"Window {windowId} is not foreground after clicking element [{cached.Index}]. Refusing to send Ctrl+A + Backspace.");
                        }

                        if (!Uia.IsElementFocused(cached) && !Uia.TryFocusElementAndVerify(cached, out var focusErr))
                        {
                            throw new InvalidOperationException(
                                $"Click did not move verified keyboard focus to editable element [{cached.Index}] ({cached.ControlType} \"{cached.Name}\"): " +
                                $"{focusErr ?? "focus verification failed."} Refusing to send Ctrl+A + Backspace.");
                        }

                        string typeMethod = Input.TypeText(value, method: "unicode", clearFirst: true, pressEnter: false, sensitive: sensitive, ct: ct);
                        method = $"click_and_type({typeMethod})";
                    }
                }
            }

            NotifyWgcInput(windowId);
            var res = new ActionResult
            {
                Action = "set_value",
                Details = new Dictionary<string, object?>
                {
                    ["windowId"] = windowId,
                    ["element"] = target != null
                        ? $"target{target.Describe()} -> {cached.ControlType} \"{cached.Name}\""
                        : $"[{cached.Index}] {cached.ControlType} \"{cached.Name}\"",
                    ["method"] = method,
                    ["length"] = value.Length,
                    ["sensitive"] = sensitive
                }
            };
            res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
            res.PostActionSummary = BuildPostActionSummary(priorFg, windowId, res.RefreshedState);
            if (restoreFocus)
            {
                res.Details["focusRestored"] = TryRestorePreviousFocus(priorFg, windowId);
                restoreHandled = true;
            }
            return res;
        }
        finally
        {
            lease?.Dispose();
            targetRelease?.Invoke();
            if (restoreFocus && !restoreHandled)
                TryRestorePreviousFocus(priorFg, windowId);
        }
    }

    public async Task<ActionResult> TypeTextAsync(
        long? windowId,
        string text,
        string method = "auto",
        bool clearFirst = false,
        bool pressEnter = false,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default,
        bool sensitive = false,
        bool restoreFocus = false)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        IntPtr priorFg = GetForegroundWindow();
        bool restoreHandled = false;
        try
        {
            if (windowId.HasValue && windowId.Value != 0)
            {
                ActivateAndVerifyForeground(windowId.Value, "type_text");
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            else
            {
                EnsureForegroundNotHigherPrivilegeIfUntargeted("type_text");
            }

            string usedMethod = Input.TypeText(text, method: method, clearFirst: clearFirst, pressEnter: pressEnter, sensitive: sensitive, ct: ct);
            NotifyWgcInput(windowId);

            var res = new ActionResult
            {
                Action = "type_text",
                Details = new Dictionary<string, object?>
                {
                    ["windowId"] = windowId,
                    ["method"] = usedMethod,
                    ["length"] = text.Length,
                    ["clearFirst"] = clearFirst,
                    ["pressEnter"] = pressEnter,
                    ["sensitive"] = sensitive
                }
            };
            res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
            res.PostActionSummary = BuildPostActionSummary(priorFg, windowId, res.RefreshedState);
            if (restoreFocus)
            {
                res.Details["focusRestored"] = TryRestorePreviousFocus(priorFg, windowId);
                restoreHandled = true;
            }
            return res;
        }
        finally
        {
            if (restoreFocus && !restoreHandled)
                TryRestorePreviousFocus(priorFg, windowId);
        }
    }

    public async Task<ActionResult> PressKeyAsync(
        long? windowId,
        string key,
        int repeat = 1,
        int holdMs = 0,
        bool useScanCode = false,
        int intervalMs = 45,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default,
        bool allowScreenReaderKeys = false,
        bool restoreFocus = false)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        int reps = Math.Clamp(repeat, 1, 50);
        int gap = Math.Clamp(intervalMs, 10, 2000);
        int perPressMs = holdMs > 0 ? Math.Clamp(holdMs, 10, 15000) : (useScanCode ? 65 : 15);
        long plannedMs = (long)reps * perPressMs + (long)(reps - 1) * gap;
        if (plannedMs > MaxPressKeyTotalDurationMs)
        {
            throw new ArgumentException(
                $"Total press_key duration ({plannedMs}ms for repeat={reps}, hold_ms={perPressMs}, interval_ms={gap}) " +
                $"exceeds maximum allowed {MaxPressKeyTotalDurationMs}ms.");
        }

        IntPtr priorFg = GetForegroundWindow();
        bool restoreHandled = false;
        try
        {
            if (windowId.HasValue && windowId.Value != 0)
            {
                ActivateAndVerifyForeground(windowId.Value, "press_key");
                await Task.Delay(45, ct).ConfigureAwait(false);
            }
            else
            {
                EnsureForegroundNotHigherPrivilegeIfUntargeted("press_key");
            }

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < reps; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (sw.ElapsedMilliseconds >= MaxPressKeyTotalDurationMs)
                {
                    throw new TimeoutException(
                        $"press_key exceeded maximum total duration of {MaxPressKeyTotalDurationMs}ms after {i} of {reps} repeats.");
                }
                if (windowId.HasValue && windowId.Value != 0 && !Windows.IsForegroundWindow(windowId.Value))
                {
                    ActivateAndVerifyForeground(windowId.Value, "press_key");
                }

                Input.PressKey(key, holdMs: holdMs, useScanCode: useScanCode, allowScreenReaderKeys: allowScreenReaderKeys, ct: ct);
                if (i + 1 < reps)
                {
                    long rem = MaxPressKeyTotalDurationMs - sw.ElapsedMilliseconds;
                    if (rem <= 0) break;
                    await Task.Delay((int)Math.Min(gap, rem), ct).ConfigureAwait(false);
                }
            }

            NotifyWgcInput(windowId);
            var res = new ActionResult
            {
                Action = "press_key",
                Details = new Dictionary<string, object?>
                {
                    ["windowId"] = windowId,
                    ["key"] = key,
                    ["repeat"] = reps,
                    ["holdMs"] = holdMs,
                    ["scancode"] = useScanCode
                }
            };
            res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
            res.PostActionSummary = BuildPostActionSummary(priorFg, windowId, res.RefreshedState);
            if (restoreFocus)
            {
                res.Details["focusRestored"] = TryRestorePreviousFocus(priorFg, windowId);
                restoreHandled = true;
            }
            return res;
        }
        finally
        {
            if (restoreFocus && !restoreHandled)
                TryRestorePreviousFocus(priorFg, windowId);
        }
    }

    public async Task<ActionResult> HoldKeyAsync(
        long? windowId,
        string key,
        int durationMs = 500,
        bool useScanCode = true,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default,
        bool allowScreenReaderKeys = false,
        bool restoreFocus = false)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        IntPtr priorFg = GetForegroundWindow();
        bool restoreHandled = false;
        try
        {
            if (windowId.HasValue && windowId.Value != 0)
            {
                ActivateAndVerifyForeground(windowId.Value, "hold_key");
                await Task.Delay(45, ct).ConfigureAwait(false);
            }
            else
            {
                EnsureForegroundNotHigherPrivilegeIfUntargeted("hold_key");
            }

            int clamped = Math.Clamp(durationMs, 30, 15000);
            Input.HoldKey(key, clamped, useScanCode: useScanCode, allowScreenReaderKeys: allowScreenReaderKeys, ct: ct);
            NotifyWgcInput(windowId);

            var res = new ActionResult
            {
                Action = "hold_key",
                Details = new Dictionary<string, object?>
                {
                    ["windowId"] = windowId,
                    ["key"] = key,
                    ["durationMs"] = clamped,
                    ["scancode"] = useScanCode
                }
            };
            res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
            res.PostActionSummary = BuildPostActionSummary(priorFg, windowId, res.RefreshedState);
            if (restoreFocus)
            {
                res.Details["focusRestored"] = TryRestorePreviousFocus(priorFg, windowId);
                restoreHandled = true;
            }
            return res;
        }
        finally
        {
            if (restoreFocus && !restoreHandled)
                TryRestorePreviousFocus(priorFg, windowId);
        }
    }

    public async Task<ActionResult> MouseRelativeAsync(
        long? windowId,
        int dx,
        int dy,
        int steps = 12,
        int durationMs = 180,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        IntPtr priorFg = GetForegroundWindow();
        var curtain = Windows.DetectScreenCurtain(windowId);
        if (curtain != null && curtain.BlocksMouseClicks)
            throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(curtain, "mouse_relative", hasElementIndex: false));

        if (windowId.HasValue && windowId.Value != 0)
        {
            ActivateAndVerifyForeground(windowId.Value, "mouse_relative");
            await Task.Delay(45, ct).ConfigureAwait(false);
        }
        else
        {
            EnsureForegroundNotHigherPrivilegeIfUntargeted("mouse_relative");
        }

        Input.MoveMouseRelative(dx, dy, steps, durationMs, ct);
        NotifyWgcInput(windowId);

        var res = new ActionResult
        {
            Action = "mouse_relative",
            Details = new Dictionary<string, object?>
            {
                ["windowId"] = windowId,
                ["dx"] = dx,
                ["dy"] = dy,
                ["steps"] = steps,
                ["durationMs"] = durationMs
            }
        };
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
        res.PostActionSummary = BuildPostActionSummary(priorFg, windowId, res.RefreshedState);
        return res;
    }

    public async Task<ActionResult> ScrollAsync(
        long? windowId,
        double x,
        double y,
        int scrollX,
        int scrollY,
        string? screenshotId = null,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        IntPtr priorFg = GetForegroundWindow();
        int screenX, screenY;
        long? effectiveWinId = windowId;
        bool directOwnedPopup = false;
        long occlusionWinId = 0;

        if (!string.IsNullOrWhiteSpace(screenshotId))
        {
            var ss = State.GetScreenshot(screenshotId)
                ?? throw new InvalidOperationException($"screenshot_id '{screenshotId}' not found or expired.");

            ResolveScreenshotTargetWindow(ss, ref effectiveWinId, out occlusionWinId, out directOwnedPopup);
            ValidateCachedScreenshotNotStale(ss);
            (screenX, screenY) = ss.ToScreenPoint(x, y);
        }
        else if (effectiveWinId.HasValue && effectiveWinId.Value != 0)
        {
            // Restore minimized window BEFORE reading window origin for relative coords.
            var win = ActivateAndVerifyForeground(effectiveWinId.Value, "scroll");
            await Task.Delay(40, ct).ConfigureAwait(false);
            screenX = win.X + (int)Math.Round(x);
            screenY = win.Y + (int)Math.Round(y);
            occlusionWinId = win.Id;
        }
        else
        {
            screenX = (int)Math.Round(x);
            screenY = (int)Math.Round(y);
        }

        // Check Screen Curtain EVEN when window_id is omitted/0!
        var curtain = Windows.DetectScreenCurtain(occlusionWinId != 0 ? occlusionWinId : effectiveWinId);
        if (curtain != null && curtain.BlocksMouseClicks)
            throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(curtain, "scroll", hasElementIndex: false));

        if (directOwnedPopup && occlusionWinId != 0)
        {
            var popWin = Windows.GetWindow(occlusionWinId);
            EnsureTargetNotHigherPrivilege(popWin, "scroll");
            await EnsurePointNotOccludedAsync(occlusionWinId, screenX, screenY, "scroll", ct, allowActivateRetry: false).ConfigureAwait(false);
        }
        else if (effectiveWinId.HasValue && effectiveWinId.Value != 0)
        {
            if (!string.IsNullOrWhiteSpace(screenshotId))
            {
                ActivateAndVerifyForeground(effectiveWinId.Value, "scroll");
                await Task.Delay(40, ct).ConfigureAwait(false);
            }
            await EnsurePointNotOccludedAsync(effectiveWinId.Value, screenX, screenY, "scroll", ct).ConfigureAwait(false);
        }
        else
        {
            EnsureForegroundNotHigherPrivilegeIfUntargeted("scroll");
            var occ = Windows.InspectPointOcclusion(0, screenX, screenY);
            if (occ.IsScreenCurtain)
                throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occ, "scroll", hasElementIndex: false));
            EnsureUntargetedPointNotHigherPrivilege(occ, "scroll");
        }

        Input.Scroll(screenX, screenY, scrollX, scrollY, ct);
        NotifyWgcInput(effectiveWinId);

        var res = new ActionResult
        {
            Action = "scroll",
            Details = new Dictionary<string, object?>
            {
                ["windowId"] = effectiveWinId,
                ["screenX"] = screenX,
                ["screenY"] = screenY,
                ["scrollX"] = scrollX,
                ["scrollY"] = scrollY
            }
        };
        res.RefreshedState = await MaybeRefreshAsync(effectiveWinId, refresh, settleMs, ct).ConfigureAwait(false);
        res.PostActionSummary = BuildPostActionSummary(priorFg, effectiveWinId, res.RefreshedState);
        return res;
    }

    public async Task<ActionResult> DragAsync(
        long? windowId,
        double fromX,
        double fromY,
        double toX,
        double toY,
        string? screenshotId = null,
        string button = "left",
        int durationMs = 280,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        IntPtr priorFg = GetForegroundWindow();
        int sx1, sy1, sx2, sy2;
        long? effectiveWinId = windowId;
        bool directOwnedPopup = false;
        long occlusionWinId = 0;

        if (!string.IsNullOrWhiteSpace(screenshotId))
        {
            var ss = State.GetScreenshot(screenshotId)
                ?? throw new InvalidOperationException($"screenshot_id '{screenshotId}' not found or expired.");

            ResolveScreenshotTargetWindow(ss, ref effectiveWinId, out occlusionWinId, out directOwnedPopup);
            ValidateCachedScreenshotNotStale(ss);
            (sx1, sy1) = ss.ToScreenPoint(fromX, fromY);
            (sx2, sy2) = ss.ToScreenPoint(toX, toY);
        }
        else if (effectiveWinId.HasValue && effectiveWinId.Value != 0)
        {
            // Restore minimized window BEFORE reading window origin for relative coords.
            var win = ActivateAndVerifyForeground(effectiveWinId.Value, "drag");
            await Task.Delay(50, ct).ConfigureAwait(false);
            sx1 = win.X + (int)Math.Round(fromX);
            sy1 = win.Y + (int)Math.Round(fromY);
            sx2 = win.X + (int)Math.Round(toX);
            sy2 = win.Y + (int)Math.Round(toY);
            occlusionWinId = win.Id;
        }
        else
        {
            sx1 = (int)Math.Round(fromX);
            sy1 = (int)Math.Round(fromY);
            sx2 = (int)Math.Round(toX);
            sy2 = (int)Math.Round(toY);
        }

        // Check Screen Curtain EVEN when window_id is omitted/0!
        var curtain = Windows.DetectScreenCurtain(occlusionWinId != 0 ? occlusionWinId : effectiveWinId);
        if (curtain != null && curtain.BlocksMouseClicks)
            throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(curtain, "drag", hasElementIndex: false));

        if (directOwnedPopup && occlusionWinId != 0)
        {
            var popWin = Windows.GetWindow(occlusionWinId);
            EnsureTargetNotHigherPrivilege(popWin, "drag");
            await EnsurePointNotOccludedAsync(occlusionWinId, sx1, sy1, "drag", ct, allowActivateRetry: false).ConfigureAwait(false);
            await EnsurePointNotOccludedAsync(occlusionWinId, sx2, sy2, "drag", ct, allowActivateRetry: false).ConfigureAwait(false);
        }
        else if (effectiveWinId.HasValue && effectiveWinId.Value != 0)
        {
            if (!string.IsNullOrWhiteSpace(screenshotId))
            {
                ActivateAndVerifyForeground(effectiveWinId.Value, "drag");
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            // Verify BOTH start AND destination points are unoccluded and not covered by Screen Curtain!
            await EnsurePointNotOccludedAsync(effectiveWinId.Value, sx1, sy1, "drag", ct).ConfigureAwait(false);
            await EnsurePointNotOccludedAsync(effectiveWinId.Value, sx2, sy2, "drag", ct).ConfigureAwait(false);
        }
        else
        {
            EnsureForegroundNotHigherPrivilegeIfUntargeted("drag");
            var occStart = Windows.InspectPointOcclusion(0, sx1, sy1);
            if (occStart.IsScreenCurtain)
                throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occStart, "drag", hasElementIndex: false));
            EnsureUntargetedPointNotHigherPrivilege(occStart, "drag");
            var occEnd = Windows.InspectPointOcclusion(0, sx2, sy2);
            if (occEnd.IsScreenCurtain)
                throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occEnd, "drag", hasElementIndex: false));
            EnsureUntargetedPointNotHigherPrivilege(occEnd, "drag");
        }

        Input.Drag(sx1, sy1, sx2, sy2, button, durationMs, ct);
        NotifyWgcInput(effectiveWinId);

        var res = new ActionResult
        {
            Action = "drag",
            Details = new Dictionary<string, object?>
            {
                ["windowId"] = effectiveWinId,
                ["fromScreen"] = new { x = sx1, y = sy1 },
                ["toScreen"] = new { x = sx2, y = sy2 },
                ["button"] = button,
                ["durationMs"] = durationMs
            }
        };
        res.RefreshedState = await MaybeRefreshAsync(effectiveWinId, refresh, settleMs, ct).ConfigureAwait(false);
        res.PostActionSummary = BuildPostActionSummary(priorFg, effectiveWinId, res.RefreshedState);
        return res;
    }

    public async Task<ActionResult> PerformSecondaryActionAsync(
        long windowId,
        int? elementIndex,
        string action,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default,
        UiaTargetSelector? target = null)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        if ((elementIndex.HasValue && target != null) || (!elementIndex.HasValue && target == null))
        {
            throw new ComputerUseException(
                ComputerUseErrorCodes.InvalidArgument,
                "secondary_action",
                "none",
                "Provide exactly one of element_index or target for secondary_action.");
        }

        IntPtr priorFg = GetForegroundWindow();
        var win = Windows.GetWindow(windowId);

        SessionState.ElementLease? lease = null;
        Action? targetRelease = null;
        CachedElement cached;

        try
        {
            if (target != null)
            {
                (cached, targetRelease) = await ResolveSingleTargetElementAsync(win, target, "secondary_action", ct).ConfigureAwait(false);
            }
            else
            {
                lease = State.TryAcquireElement(windowId, elementIndex!.Value, out var acquireErr);
                if (lease == null)
                    throw new InvalidOperationException(acquireErr ?? "Element not found.");
                ValidateObservationWindowMatch(lease.Observation, win);
                cached = lease.Element;
            }

            var curtain = Windows.DetectScreenCurtain(windowId);
            bool curtainBlocksMouse = curtain != null && curtain.BlocksMouseClicks;
            string norm = (action ?? "").Trim().ToLowerInvariant().Replace("_", " ").Replace("-", " ");

            string outcome;
            if (norm is "context menu" or "contextmenu" or "right click" or "rightclick")
            {
                if (curtainBlocksMouse)
                {
                    outcome = Uia.PerformSecondaryAction(cached, action!, Input, allowMouseFallback: false);
                }
                else
                {
                    ActivateAndVerifyForeground(windowId, "secondary_action");
                    await Task.Delay(40, ct).ConfigureAwait(false);
                    var (sx, sy) = Uia.GetElementClickPoint(cached);
                    await EnsurePointNotOccludedAsync(windowId, sx, sy, "right-click", ct).ConfigureAwait(false);
                    outcome = Uia.PerformSecondaryAction(cached, action!, Input, allowMouseFallback: true);
                }
            }
            else if (norm is "invoke" or "click" or "press" or "scroll up" or "scrollup" or "scroll down" or "scrolldown" or "scroll left" or "scrollleft" or "scroll right" or "scrollright")
            {
                // Try pure UIA FIRST without activating the window or stealing screen reader focus!
                try
                {
                    outcome = Uia.PerformSecondaryAction(cached, action!, Input, allowMouseFallback: false);
                }
                catch (InvalidOperationException ex) when (!curtainBlocksMouse && ex.Message.Contains("fallback is blocked", StringComparison.OrdinalIgnoreCase))
                {
                    // Pure UIA pattern unavailable and no blocking Screen Curtain: activate, verify occlusion, then allow mouse fallback.
                    ActivateAndVerifyForeground(windowId, "secondary_action");
                    await Task.Delay(40, ct).ConfigureAwait(false);
                    var (sx, sy) = Uia.GetElementClickPoint(cached);
                    await EnsurePointNotOccludedAsync(windowId, sx, sy, norm.StartsWith("scroll", StringComparison.Ordinal) ? "scroll" : "click", ct).ConfigureAwait(false);
                    outcome = Uia.PerformSecondaryAction(cached, action!, Input, allowMouseFallback: true);
                }
            }
            else
            {
                // Pure UIA action (Expand, Collapse, Toggle, Select, AddToSelection, RemoveFromSelection, ScrollIntoView, Focus, Raise, Increment, Decrement)
                outcome = Uia.PerformSecondaryAction(cached, action!, Input, allowMouseFallback: false);
            }

            NotifyWgcInput(windowId);

            var res = new ActionResult
            {
                Action = "secondary_action",
                Details = new Dictionary<string, object?>
                {
                    ["windowId"] = windowId,
                    ["element"] = target != null
                        ? $"target{target.Describe()} -> {cached.ControlType} \"{cached.Name}\""
                        : $"[{cached.Index}] {cached.ControlType} \"{cached.Name}\"",
                    ["requestedAction"] = action,
                    ["outcome"] = outcome
                }
            };
            res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
            res.PostActionSummary = BuildPostActionSummary(priorFg, windowId, res.RefreshedState);
            return res;
        }
        finally
        {
            lease?.Dispose();
            targetRelease?.Invoke();
        }
    }

    public async Task<ActionResult> ExecuteSequenceAsync(
        long? windowId,
        JsonArray steps,
        bool defaultScanCode = true,
        string refresh = "screenshot",
        int settleMs = 180,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        if (steps == null || steps.Count == 0)
            throw new ArgumentException("steps array must contain at least one action.");
        if (steps.Count > MaxSequenceSteps)
            throw new ArgumentException($"steps array length ({steps.Count}) exceeds maximum allowed ({MaxSequenceSteps}).");

        IntPtr priorFg = GetForegroundWindow();
        bool initialActivated = false;

        var seqSw = Stopwatch.StartNew();
        int executed = 0;

        for (int stepIndex = 0; stepIndex < steps.Count; stepIndex++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (seqSw.ElapsedMilliseconds >= MaxSequenceTotalDurationMs)
                {
                    throw new TimeoutException(
                        $"Sequence exceeded maximum total duration of {MaxSequenceTotalDurationMs}ms.");
                }

                var node = steps[stepIndex];
                if (node is not JsonObject step)
                    throw new ArgumentException($"Sequence step at index {stepIndex} must be a JSON object.");

                string type = (TryGetStepString(step, "type") ?? "").Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(type))
                    throw new ArgumentException($"Sequence step at index {stepIndex} is missing required string 'type'.");

                bool isWaitStep = type is "wait" or "sleep";
                var clickStepTarget = type == "click" ? TryGetStepTarget(step, "target") : null;
                bool isPureUiaClick = type == "click" &&
                                      (TryGetStepInt(step, "element_index").HasValue || clickStepTarget != null) &&
                                      !TryGetStepDouble(step, "x").HasValue &&
                                      !TryGetStepDouble(step, "y").HasValue;
                bool hasScreenshotTarget = (type is "click" or "scroll") &&
                                           !string.IsNullOrWhiteSpace(TryGetStepString(step, "screenshot_id"));
                if (!isWaitStep && !isPureUiaClick)
                {
                    if (windowId.HasValue && windowId.Value != 0)
                    {
                        if (!initialActivated || !Windows.IsForegroundWindow(windowId.Value))
                        {
                            ActivateAndVerifyForeground(windowId.Value, $"sequence step {stepIndex} ({type})");
                            if (!initialActivated)
                            {
                                initialActivated = true;
                                await Task.Delay(50, ct).ConfigureAwait(false);
                            }
                        }
                    }
                    else if (!hasScreenshotTarget)
                    {
                        EnsureForegroundNotHigherPrivilegeIfUntargeted($"sequence step {stepIndex} ({type})");
                    }
                }

                switch (type)
                {
                    case "press_key" or "key":
                    {
                        string key = TryGetStepString(step, "key")
                            ?? TryGetStepString(step, "keys")
                            ?? throw new ArgumentException("press_key step requires 'key'.");
                        // Compute per-step scancode BEFORE default hold_ms!
                        bool sc = TryGetStepBool(step, "scancode") ?? defaultScanCode;
                        int rawHold = TryGetStepInt(step, "hold_ms") ?? (sc ? 65 : 20);
                        int reps = Math.Clamp(TryGetStepInt(step, "repeat") ?? 1, 1, 30);
                        int gap = Math.Clamp(TryGetStepInt(step, "interval_ms") ?? 50, 10, 2000);
                        bool allowSr = TryGetStepBool(step, "allow_screen_reader_keys") ?? false;

                        for (int i = 0; i < reps; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (i > 0)
                            {
                                if (windowId.HasValue && windowId.Value != 0)
                                {
                                    if (!Windows.IsForegroundWindow(windowId.Value))
                                        ActivateAndVerifyForeground(windowId.Value, $"sequence step {stepIndex} (press_key repeat {i + 1})");
                                }
                                else
                                {
                                    EnsureForegroundNotHigherPrivilegeIfUntargeted($"sequence step {stepIndex} (press_key repeat {i + 1})");
                                }
                            }
                            long remHold = MaxSequenceTotalDurationMs - seqSw.ElapsedMilliseconds;
                            if (remHold < 10)
                                throw new TimeoutException($"Sequence exceeded maximum total duration of {MaxSequenceTotalDurationMs}ms.");
                            int hold = Math.Clamp(rawHold, 10, (int)Math.Min(15000, remHold));
                            Input.PressKey(key, holdMs: hold, useScanCode: sc, allowScreenReaderKeys: allowSr, ct: ct);
                            if (i + 1 < reps)
                            {
                                long rem = MaxSequenceTotalDurationMs - seqSw.ElapsedMilliseconds;
                                if (rem <= 0) break;
                                await Task.Delay((int)Math.Min(gap, rem), ct).ConfigureAwait(false);
                            }
                        }
                        break;
                    }

                    case "hold_key" or "hold":
                    {
                        string key = TryGetStepString(step, "key")
                            ?? TryGetStepString(step, "keys")
                            ?? throw new ArgumentException("hold_key step requires 'key'.");
                        int rawDur = TryGetStepInt(step, "duration_ms") ?? TryGetStepInt(step, "hold_ms") ?? 500;
                        long rem = MaxSequenceTotalDurationMs - seqSw.ElapsedMilliseconds;
                        if (rem < 30)
                            throw new TimeoutException($"Sequence exceeded maximum total duration of {MaxSequenceTotalDurationMs}ms.");
                        int dur = Math.Clamp(rawDur, 30, (int)Math.Min(15000, rem));
                        bool sc = TryGetStepBool(step, "scancode") ?? defaultScanCode;
                        bool allowSr = TryGetStepBool(step, "allow_screen_reader_keys") ?? false;
                        Input.HoldKey(key, dur, useScanCode: sc, allowScreenReaderKeys: allowSr, ct: ct);
                        break;
                    }

                    case "mouse_relative" or "look":
                    {
                        var curtain = Windows.DetectScreenCurtain(windowId);
                        if (curtain != null && curtain.BlocksMouseClicks)
                            throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(curtain, "mouse_relative", hasElementIndex: false));

                        int dx = TryGetStepInt(step, "dx") ?? 0;
                        int dy = TryGetStepInt(step, "dy") ?? 0;
                        int st = TryGetStepInt(step, "steps") ?? 12;
                        int rawDur = TryGetStepInt(step, "duration_ms") ?? 180;
                        long rem = MaxSequenceTotalDurationMs - seqSw.ElapsedMilliseconds;
                        int dur = Math.Clamp(rawDur, 0, (int)Math.Min(5000, Math.Max(0, rem)));
                        Input.MoveMouseRelative(dx, dy, st, dur, ct);
                        break;
                    }

                    case "click":
                    {
                        double? x = TryGetStepDouble(step, "x");
                        double? y = TryGetStepDouble(step, "y");
                        int? idx = TryGetStepInt(step, "element_index");
                        string? ssId = TryGetStepString(step, "screenshot_id");
                        string btn = TryGetStepString(step, "button") ?? "left";
                        int cnt = TryGetStepInt(step, "click_count") ?? TryGetStepInt(step, "clicks") ?? 1;
                        var mods = TryGetStepStringList(step, "modifiers");
                        await ClickAsync(windowId, idx, x, y, ssId, btn, cnt, mods, "none", 0, ct, target: clickStepTarget).ConfigureAwait(false);
                        break;
                    }

                    case "scroll":
                    {
                        double? xOpt = TryGetStepDouble(step, "x");
                        double? yOpt = TryGetStepDouble(step, "y");
                        if (!xOpt.HasValue || !yOpt.HasValue)
                            throw new ArgumentException("scroll step requires both 'x' and 'y' coordinates.");
                        double x = xOpt.Value;
                        double y = yOpt.Value;
                        string? ssId = TryGetStepString(step, "screenshot_id");
                        int sx = TryGetStepInt(step, "scroll_x") ?? 0;
                        int sy = TryGetStepInt(step, "scroll_y") ?? 0;
                        string? dir = TryGetStepString(step, "direction");
                        if (!string.IsNullOrWhiteSpace(dir) && sx == 0 && sy == 0)
                        {
                            int clicks = Math.Clamp(TryGetStepInt(step, "clicks") ?? 3, 1, 50);
                            int delta = clicks * 120;
                            switch (dir.Trim().ToLowerInvariant())
                            {
                                case "down": sy = delta; break;
                                case "up": sy = -delta; break;
                                case "right": sx = delta; break;
                                case "left": sx = -delta; break;
                                default:
                                    throw new ArgumentException($"Unknown scroll direction '{dir}'. Supported: up, down, left, right.");
                            }
                        }
                        if (sx == 0 && sy == 0)
                            throw new ArgumentException("scroll step requires 'direction' or non-zero 'scroll_x'/'scroll_y'.");
                        await ScrollAsync(windowId, x, y, sx, sy, ssId, "none", 0, ct).ConfigureAwait(false);
                        break;
                    }

                    case "type":
                    {
                        string text = TryGetStepString(step, "text") ?? "";
                        string method = TryGetStepString(step, "method") ?? "auto";
                        bool clearFirst = TryGetStepBool(step, "clear_first") ?? false;
                        bool enter = TryGetStepBool(step, "press_enter") ?? false;
                        bool sensitive = TryGetStepBool(step, "sensitive") ?? false;
                        Input.TypeText(text, method, clearFirst, enter, sensitive, ct);
                        break;
                    }

                    case "wait" or "sleep":
                    {
                        int ms = Math.Clamp(TryGetStepInt(step, "ms") ?? 200, 0, 10000);
                        long rem = MaxSequenceTotalDurationMs - seqSw.ElapsedMilliseconds;
                        if (ms > rem)
                            throw new TimeoutException($"Wait step ({ms}ms) would exceed maximum sequence duration of {MaxSequenceTotalDurationMs}ms.");
                        await Task.Delay(ms, ct).ConfigureAwait(false);
                        break;
                    }

                    default:
                        throw new ArgumentException(
                            $"Unknown sequence step type '{type}'. Supported: press_key, hold_key, mouse_relative, click, scroll, type, wait.");
                }

                executed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (SequenceExecutionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new SequenceExecutionException(executed, stepIndex, ex.Message, ex);
            }
        }

        var res = new ActionResult
        {
            Action = "sequence",
            Details = new Dictionary<string, object?>
            {
                ["windowId"] = windowId,
                ["stepsExecuted"] = executed,
                ["elapsedMs"] = seqSw.ElapsedMilliseconds
            }
        };
        NotifyWgcInput(windowId);
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
        res.PostActionSummary = BuildPostActionSummary(priorFg, windowId, res.RefreshedState);
        return res;
    }

    public async Task<Dictionary<string, object?>> WaitForAsync(
        int ms = 500,
        string? waitForWindowTitle = null,
        int timeoutMs = 5000,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(waitForWindowTitle))
        {
            var sw = Stopwatch.StartNew();
            int cap = Math.Clamp(timeoutMs, 200, 30000);
            while (sw.ElapsedMilliseconds < cap)
            {
                ct.ThrowIfCancellationRequested();
                var found = Windows.ListWindows(waitForWindowTitle);
                if (found.Count > 0)
                {
                    return new Dictionary<string, object?>
                    {
                        ["status"] = "ok",
                        ["matched"] = true,
                        ["elapsedMs"] = sw.ElapsedMilliseconds,
                        ["windows"] = found
                    };
                }
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
            return new Dictionary<string, object?>
            {
                ["status"] = "timeout",
                ["matched"] = false,
                ["elapsedMs"] = sw.ElapsedMilliseconds,
                ["query"] = waitForWindowTitle
            };
        }

        int clamped = Math.Clamp(ms, 0, 15000);
        await Task.Delay(clamped, ct).ConfigureAwait(false);
        return new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["waitedMs"] = clamped
        };
    }

    public Dictionary<string, object?> WaitFor(int ms = 500, string? waitForWindowTitle = null, int timeoutMs = 5000) =>
        WaitForAsync(ms, waitForWindowTitle, timeoutMs, CancellationToken.None).GetAwaiter().GetResult();

    internal static string BuildScreenCurtainBlockedMessage(WindowManager.PointOcclusionInfo hit, string operation, bool hasElementIndex)
    {
        string proc = string.IsNullOrWhiteSpace(hit.ActualProcessName) ? "xvsrd.exe" : hit.ActualProcessName;
        string toggle = hit.ScreenCurtain != null && !string.IsNullOrWhiteSpace(hit.ScreenCurtain.ToggleShortcut)
            ? hit.ScreenCurtain.ToggleShortcut
            : "Ctrl+Alt+\\";
        string provider = hit.ScreenCurtain != null && !string.IsNullOrWhiteSpace(hit.ScreenCurtain.Provider)
            ? hit.ScreenCurtain.Provider
            : "Sense Reader";

        string extra = operation.Equals("scroll", StringComparison.OrdinalIgnoreCase)
            ? "Use keyboard navigation (PageDown/PageUp/Arrow keys), computer_secondary_action('ScrollIntoView') or UIA ScrollPattern actions on scroll-capable controls, or ego-browser / scripts/cdp_helper.py for web pages."
            : hasElementIndex
                ? "This element did not expose a direct UIA Invoke/Toggle/Select/Expand pattern; use computer_secondary_action('Focus') + keyboard (Tab/Enter/Space), computer_set_value, or ego-browser / scripts/cdp_helper.py for web pages."
                : "Use computer_click with element_index (auto-uses UIA semantic actions), pure UIA computer_secondary_action patterns, computer_set_value, keyboard navigation (Focus + Tab/Enter/Space), or ego-browser / scripts/cdp_helper.py for web pages.";

        return $"{provider} Screen Curtain ({proc}, hwnd={hit.ActualWindowId}, class='{hit.ActualClassName}') is active and blocks physical mouse {operation}. " +
               "Screen Curtain is a privacy feature that blacks out the physical monitor — it is NOT a transparent overlay. " +
               extra + $" Never disable Screen Curtain ({toggle}) without explicit user permission.";
    }

    internal static string BuildScreenCurtainBlockedMessage(ScreenCurtainInfo curtain, string operation, bool hasElementIndex)
    {
        var hit = new WindowManager.PointOcclusionInfo
        {
            IsTarget = false,
            ActualWindowId = curtain.WindowId,
            ActualProcessName = curtain.Process,
            ActualClassName = curtain.ClassName,
            IsScreenCurtain = true,
            ScreenCurtain = curtain
        };
        return BuildScreenCurtainBlockedMessage(hit, operation, hasElementIndex);
    }

    private static string BuildOccludedPointMessage(WindowManager.PointOcclusionInfo hit, int screenX, int screenY)
    {
        string procPart = string.IsNullOrWhiteSpace(hit.ActualProcessName) ? "" : $", process='{hit.ActualProcessName}'";
        string clsPart = string.IsNullOrWhiteSpace(hit.ActualClassName) ? "" : $", class='{hit.ActualClassName}'";
        return $"Target point ({screenX}, {screenY}) is occluded by another window (id={hit.ActualWindowId}, title='{hit.ActualTitle}'{procPart}{clsPart}). " +
               "Call computer_activate_window or computer_list_windows to inspect modals/overlays, refresh state, and retry.";
    }

    private async Task<WindowManager.PointOcclusionInfo> CheckPointOcclusionAsync(
        long targetWindowId,
        int screenX,
        int screenY,
        CancellationToken ct,
        bool allowActivateRetry = true)
    {
        var occ = Windows.InspectPointOcclusion(targetWindowId, screenX, screenY);
        if (occ.IsTarget || occ.IsScreenCurtain || !allowActivateRetry)
            return occ;

        Windows.ActivateWindow(targetWindowId);
        await Task.Delay(90, ct).ConfigureAwait(false);
        return Windows.InspectPointOcclusion(targetWindowId, screenX, screenY);
    }

    private async Task EnsurePointNotOccludedAsync(
        long targetWindowId,
        int screenX,
        int screenY,
        string operation,
        CancellationToken ct,
        bool allowActivateRetry = true)
    {
        var occ = await CheckPointOcclusionAsync(targetWindowId, screenX, screenY, ct, allowActivateRetry).ConfigureAwait(false);
        if (occ.IsTarget)
            return;

        if (occ.IsScreenCurtain)
            throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occ, operation, hasElementIndex: false));

        throw new InvalidOperationException(BuildOccludedPointMessage(occ, screenX, screenY));
    }

    private void ResolveScreenshotTargetWindow(
        CachedScreenshot ss,
        ref long? effectiveWinId,
        out long validationWinId,
        out bool directTransientPopup)
    {
        validationWinId = 0;
        directTransientPopup = false;

        if (ss.WindowId == 0)
            return;

        if (effectiveWinId.HasValue && effectiveWinId.Value != 0 && ss.WindowId != effectiveWinId.Value)
        {
            if (!IsOwnedOrTransientPopupOf(ss.WindowId, effectiveWinId.Value))
            {
                throw new InvalidOperationException(
                    $"screenshot_id '{ss.Id}' belongs to window {ss.WindowId}, not window {effectiveWinId.Value}.");
            }
        }

        validationWinId = ss.WindowId;
        if (Windows.IsTransientPopupWindow(ss.WindowId))
        {
            // Transient menus/dropdowns/tooltips would dismiss if we activated their owner.
            directTransientPopup = true;
            if (!effectiveWinId.HasValue || effectiveWinId.Value == 0)
                effectiveWinId = ss.WindowId;
        }
        else
        {
            // Regular windows and standard owned dialogs (e.g., Save As / #32770 modals) should be activated normally.
            effectiveWinId = ss.WindowId;
        }
    }

    private void EnsureUntargetedPointNotHigherPrivilege(WindowManager.PointOcclusionInfo occ, string operation)
    {
        if (occ.ActualWindowId == 0)
            return;
        WindowInfo actualWin;
        try
        {
            actualWin = Windows.GetWindow(occ.ActualWindowId);
        }
        catch
        {
            return;
        }
        EnsureTargetNotHigherPrivilege(actualWin, operation);
    }

    internal static (bool IncludeScreenshot, bool IncludeText, bool ShouldRefresh) ParseRefreshMode(string? refresh)
    {
        string mode = (refresh ?? "none").Trim().ToLowerInvariant();
        return mode switch
        {
            "" or "none" or "false" => (false, false, false),
            "screenshot" => (true, false, true),
            "text" => (false, true, true),
            "both" or "true" => (true, true, true),
            _ => throw new ArgumentException($"Invalid refresh mode '{refresh}'. Supported: none, screenshot, text, both.")
        };
    }

    private async Task<WindowStateResult?> MaybeRefreshAsync(
        long? windowId,
        string refresh,
        int settleMs,
        CancellationToken ct = default)
    {
        var (incShot, incText, shouldRefresh) = ParseRefreshMode(refresh);
        if (!shouldRefresh) return null;

        await Task.Delay(Math.Clamp(settleMs, 30, 3000), ct).ConfigureAwait(false);
        if (windowId.HasValue && windowId.Value != 0 && !IsWindow(new IntPtr(windowId.Value)))
            return null;

        try
        {
            return await GetWindowStateAsync(windowId, includeScreenshot: incShot, includeText: incText, ct: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch when (windowId.HasValue && windowId.Value != 0 && !IsWindow(new IntPtr(windowId.Value)))
        {
            // Action legitimately closed the target window or modal dialog; do not turn a successful action into an error.
            return null;
        }
    }

    // --- Safe exact JSON step parameter readers ---

    private static string? TryGetStepString(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue val && val.TryGetValue<string>(out var s)) return s;
        throw new ArgumentException($"Step parameter '{key}' must be a string.");
    }

    private static bool? TryGetStepBool(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue val && val.TryGetValue<bool>(out var b)) return b;
        throw new ArgumentException($"Step parameter '{key}' must be a boolean.");
    }

    private static int? TryGetStepInt(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<int>(out var i)) return i;
            if (val.TryGetValue<long>(out var l) && l >= int.MinValue && l <= int.MaxValue) return (int)l;
            if (val.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue)
                return Convert.ToInt32(d);
        }
        throw new ArgumentException($"Step parameter '{key}' must be an integer.");
    }

    private static double? TryGetStepDouble(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
            if (val.TryGetValue<long>(out var l)) return l;
            if (val.TryGetValue<int>(out var i)) return i;
        }
        throw new ArgumentException($"Step parameter '{key}' must be a finite number.");
    }

    private static List<string>? TryGetStepStringList(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is not JsonArray arr)
            throw new ArgumentException($"Step parameter '{key}' must be an array of strings.");

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (item == null) continue;
            if (item is JsonValue val && val.TryGetValue<string>(out var s))
                list.Add(s);
            else
                throw new ArgumentException($"Step parameter '{key}' elements must be strings.");
        }
        return list;
    }

    private static UiaTargetSelector? TryGetStepTarget(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null) return null;
        if (node is not JsonObject targetObj)
            throw new ArgumentException($"Step parameter '{key}' must be an object with name, role, and/or automationId.");

        string? name = TryGetStepString(targetObj, "name");
        string? role = TryGetStepString(targetObj, "role");
        string? autoId = TryGetStepString(targetObj, "automationId") ?? TryGetStepString(targetObj, "automation_id");
        var selector = new UiaTargetSelector { Name = name, Role = role, AutomationId = autoId };
        if (!selector.HasAnyCriterion)
            throw new ArgumentException($"Step parameter '{key}' must specify at least one of name, role, or automationId.");
        return selector;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { Input.ReleaseAllHeldInputs(releaseCommonModifiers: false); } catch { }
        try { Input.Dispose(); } catch { }
        try { State.Dispose(); } catch { }
        try { Uia.Dispose(); } catch { }
        try { Capture.Dispose(); } catch { }
    }
}
