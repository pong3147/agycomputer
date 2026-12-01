using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace ComputerUseServer;

public sealed class ActionResult
{
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("action")] public string Action { get; set; } = "";
    [JsonPropertyName("details")] public Dictionary<string, object?> Details { get; set; } = new();
    [JsonPropertyName("refreshedState")] public WindowStateResult? RefreshedState { get; set; }
}

public sealed class ComputerUseService : IDisposable
{
    public WindowManager Windows { get; } = new();
    public ScreenCapture Capture { get; } = new();
    public UiaEngine Uia { get; } = new();
    public InputEngine Input { get; } = new();
    public SessionState State { get; } = new();

    public void EnsureDesktopUnlocked()
    {
        if (Windows.IsDesktopLocked())
            throw new InvalidOperationException("Windows desktop is currently locked (LockApp). Ask the user to unlock the desktop before continuing.");
    }

    public async Task<WindowStateResult> GetWindowStateAsync(
        long? windowId = null,
        bool includeScreenshot = true,
        bool includeText = true,
        bool includeOcr = false,
        bool annotate = false,
        int maxElements = 300,
        int maxWidth = 1440,
        bool includePopups = true,
        bool preferWgc = true,
        string format = "png",
        int quality = 85,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var warnings = new List<string>();
        if (Windows.IsDesktopLocked())
            warnings.Add("Windows desktop appears locked; screenshots may fail until unlocked.");

        var curtain = Windows.DetectScreenCurtain();
        if (curtain != null)
        {
            warnings.Add(
                $"Sense Reader Screen Curtain ({curtain.Process}, hwnd={curtain.WindowId}) is active. " +
                "This is a privacy display blackout (NOT a transparent overlay) that intentionally blocks physical mouse clicks. " +
                "WGC/PrintWindow capture, UIA semantic actions (computer_click with element_index, computer_secondary_action, computer_set_value), and keyboard input still work privately. " +
                "Never disable Screen Curtain (Ctrl+Alt+\\) without explicit user permission.");
        }

        var win = windowId.HasValue
            ? Windows.GetWindow(windowId.Value)
            : Windows.GetForegroundWindowInfo();

        string obsId = State.NextObservationId();
        var obs = new WindowObservation
        {
            ObservationId = obsId,
            WindowId = win.Id,
            WindowOriginX = win.X,
            WindowOriginY = win.Y,
            CapturedAtUtc = DateTime.UtcNow
        };

        AccessibilityInfo? a11yInfo = null;
        if (includeText || annotate)
        {
            var (info, elemMap) = await Task.Run(
                () => Uia.CaptureWindowAccessibility(win, Math.Clamp(maxElements, 20, 1000)),
                ct).ConfigureAwait(false);
            obs.Elements = elemMap;
            if (includeText)
                a11yInfo = info;
        }

        var screenshots = new List<ScreenshotInfo>();
        var cachedShots = new List<CachedScreenshot>();

        if (includeScreenshot)
        {
            if (win.IsMinimized)
            {
                warnings.Add($"Window {win.Id} ('{win.Title}') is minimized. Call computer_activate_window first to restore it before capturing a screenshot.");
            }
            else
            {
                var annotateList = annotate ? obs.Elements.Values.ToList() : null;
                var (mainShot, mainCached) = await Capture.CaptureWindowAsync(
                    win, State, maxWidth: maxWidth, zIndex: 0, isPopup: false,
                    annotateElements: annotateList, outputPath: null, preferWgc: preferWgc,
                    format: format, quality: quality, preserveLosslessForOcr: includeOcr, ct: ct).ConfigureAwait(false);

                if (mainShot != null && mainCached != null)
                {
                    screenshots.Add(mainShot);
                    cachedShots.Add(mainCached);
                    obs.ScreenshotIds.Add(mainShot.Id);
                }
                else
                {
                    warnings.Add($"Failed to capture screenshot for window {win.Id}.");
                }

                if (includePopups)
                {
                    var popups = Windows.FindOwnedPopups(win).Take(3).ToList();
                    int z = 1;
                    foreach (var p in popups)
                    {
                        ct.ThrowIfCancellationRequested();
                        var (popShot, popCached) = await Capture.CaptureWindowAsync(
                            p, State, maxWidth: maxWidth, zIndex: z++, isPopup: true,
                            annotateElements: null, outputPath: null, preferWgc: false,
                            format: format, quality: quality, preserveLosslessForOcr: false, ct: ct).ConfigureAwait(false);
                        if (popShot != null && popCached != null)
                        {
                            screenshots.Add(popShot);
                            cachedShots.Add(popCached);
                            obs.ScreenshotIds.Add(popShot.Id);
                        }
                    }
                }
            }
        }

        State.SaveObservation(obs, cachedShots);

        List<OcrLineInfo>? ocrLines = null;
        if (includeOcr && screenshots.Count > 0)
        {
            byte[]? ocrBytes = screenshots[0].LosslessPngBytes ?? screenshots[0].ImageBytes;
            if (ocrBytes != null)
                ocrLines = await Capture.RunWindowsOcrAsync(ocrBytes).ConfigureAwait(false);
        }

        return new WindowStateResult
        {
            Status = "ok",
            ObservationId = obsId,
            Window = win,
            Accessibility = a11yInfo,
            Screenshots = screenshots,
            Ocr = ocrLines,
            ScreenCurtain = curtain,
            Warnings = warnings.Count > 0 ? warnings : null
        };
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
        string format = "png",
        int quality = 85,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var win = windowId.HasValue
            ? Windows.GetWindow(windowId.Value)
            : Windows.GetForegroundWindowInfo();

        if (win.IsMinimized)
            throw new InvalidOperationException($"Window {win.Id} ('{win.Title}') is minimized. Call computer_activate_window first.");

        return await Capture.CaptureRegionAsync(
            win, State, region, x, y, width, height, zoom, includeOcr, preferWgc, format, quality, ct).ConfigureAwait(false);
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
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        int screenX, screenY;
        string targetMode;
        string? elementDesc = null;
        long? effectiveWinId = windowId;

        if (elementIndex.HasValue)
        {
            if (!effectiveWinId.HasValue)
                effectiveWinId = Windows.GetForegroundWindowInfo().Id;

            var cached = State.GetElement(effectiveWinId.Value, elementIndex.Value, out var err);
            if (cached == null)
                throw new InvalidOperationException(err ?? "Element not found.");

            elementDesc = $"[{cached.Index}] {cached.ControlType} \"{cached.Name}\"";
            Windows.ActivateWindow(effectiveWinId.Value);
            await Task.Delay(50, ct).ConfigureAwait(false);

            (screenX, screenY) = Uia.GetElementClickPoint(cached);
            var occ = CheckPointOcclusion(effectiveWinId.Value, screenX, screenY);

            if (occ.IsScreenCurtain)
            {
                bool simpleLeftClick = button.Equals("left", StringComparison.OrdinalIgnoreCase) &&
                                       clickCount == 1 &&
                                       (modifiers == null || modifiers.Count == 0);
                if (simpleLeftClick && Uia.TryActivateElementSemantically(cached, out string uiaOutcome))
                {
                    var uiaRes = new ActionResult
                    {
                        Action = "click",
                        Details = new Dictionary<string, object?>
                        {
                            ["mode"] = "element_index_uia_semantic",
                            ["windowId"] = effectiveWinId,
                            ["element"] = elementDesc,
                            ["uiaOutcome"] = uiaOutcome,
                            ["screenCurtainActive"] = true
                        }
                    };
                    uiaRes.RefreshedState = await MaybeRefreshAsync(effectiveWinId, refresh, settleMs, ct).ConfigureAwait(false);
                    return uiaRes;
                }

                throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occ, "click", hasElementIndex: true));
            }

            if (!occ.IsTarget)
            {
                throw new InvalidOperationException(BuildOccludedPointMessage(occ, screenX, screenY));
            }

            targetMode = "element_index";
            Input.Click(screenX, screenY, button, clickCount, modifiers, ct);
        }
        else if (x.HasValue && y.HasValue)
        {
            if (!string.IsNullOrWhiteSpace(screenshotId))
            {
                var ss = State.GetScreenshot(screenshotId)
                    ?? throw new InvalidOperationException($"screenshot_id '{screenshotId}' was not found or has expired. Re-observe with computer_get_window_state.");
                if (effectiveWinId.HasValue && ss.WindowId != 0 && ss.WindowId != effectiveWinId.Value)
                {
                    var popWin = Windows.GetWindow(ss.WindowId);
                    if (popWin.OwnerWindowId != effectiveWinId.Value)
                        throw new InvalidOperationException($"screenshot_id '{screenshotId}' belongs to window {ss.WindowId}, not window {effectiveWinId.Value}.");
                }
                if (!effectiveWinId.HasValue && ss.WindowId != 0)
                    effectiveWinId = ss.WindowId;

                (screenX, screenY) = ss.ToScreenPoint(x.Value, y.Value);
                targetMode = "screenshot_coord";
            }
            else if (effectiveWinId.HasValue)
            {
                var win = Windows.GetWindow(effectiveWinId.Value);
                screenX = win.X + (int)Math.Round(x.Value);
                screenY = win.Y + (int)Math.Round(y.Value);
                targetMode = "window_relative_coord";
            }
            else
            {
                screenX = (int)Math.Round(x.Value);
                screenY = (int)Math.Round(y.Value);
                targetMode = "screen_coord";
            }

            if (effectiveWinId.HasValue && effectiveWinId.Value != 0)
            {
                Windows.ActivateWindow(effectiveWinId.Value);
                await Task.Delay(50, ct).ConfigureAwait(false);
                EnsurePointNotOccluded(effectiveWinId.Value, screenX, screenY);
            }
            else
            {
                var occ = Windows.InspectPointOcclusion(0, screenX, screenY);
                if (occ.IsScreenCurtain)
                    throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occ, "click", hasElementIndex: false));
            }

            Input.Click(screenX, screenY, button, clickCount, modifiers, ct);
        }
        else
        {
            throw new ArgumentException("Provide either element_index OR both x and y coordinates.");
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
        return res;
    }

    public async Task<ActionResult> SetValueAsync(
        long windowId,
        int elementIndex,
        string value,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        var cached = State.GetElement(windowId, elementIndex, out var err);
        if (cached == null)
            throw new InvalidOperationException(err ?? "Element not found.");

        Windows.ActivateWindow(windowId);
        await Task.Delay(40, ct).ConfigureAwait(false);

        string method;
        if (!Uia.TrySetValue(cached, value, out method))
        {
            var (sx, sy) = Uia.GetElementClickPoint(cached);
            var occ = Windows.InspectPointOcclusion(windowId, sx, sy);
            if (occ.IsScreenCurtain)
            {
                try { cached.Element?.SetFocus(); } catch { }
                await Task.Delay(50, ct).ConfigureAwait(false);
                string typeMethod = Input.TypeText(value, method: "auto", clearFirst: true, pressEnter: false, ct: ct);
                method = $"focus_and_type_under_screen_curtain({typeMethod})";
            }
            else
            {
                EnsurePointNotOccluded(windowId, sx, sy);
                Input.Click(sx, sy, "left", 1, null, ct);
                await Task.Delay(60, ct).ConfigureAwait(false);
                string typeMethod = Input.TypeText(value, method: "auto", clearFirst: true, pressEnter: false, ct: ct);
                method = $"click_and_type({typeMethod})";
            }
        }

        var res = new ActionResult
        {
            Action = "set_value",
            Details = new Dictionary<string, object?>
            {
                ["windowId"] = windowId,
                ["element"] = $"[{cached.Index}] {cached.ControlType} \"{cached.Name}\"",
                ["method"] = method,
                ["length"] = value.Length
            }
        };
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
        return res;
    }

    public async Task<ActionResult> TypeTextAsync(
        long? windowId,
        string text,
        string method = "auto",
        bool clearFirst = false,
        bool pressEnter = false,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        string usedMethod = Input.TypeText(text, method: method, clearFirst: clearFirst, pressEnter: pressEnter, ct: ct);

        var res = new ActionResult
        {
            Action = "type_text",
            Details = new Dictionary<string, object?>
            {
                ["windowId"] = windowId,
                ["method"] = usedMethod,
                ["length"] = text.Length,
                ["clearFirst"] = clearFirst,
                ["pressEnter"] = pressEnter
            }
        };
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
        return res;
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
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            await Task.Delay(45, ct).ConfigureAwait(false);
        }

        int reps = Math.Clamp(repeat, 1, 50);
        int gap = Math.Clamp(intervalMs, 10, 2000);
        for (int i = 0; i < reps; i++)
        {
            ct.ThrowIfCancellationRequested();
            Input.PressKey(key, holdMs: holdMs, useScanCode: useScanCode, ct: ct);
            if (i + 1 < reps) await Task.Delay(gap, ct).ConfigureAwait(false);
        }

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
        return res;
    }

    public async Task<ActionResult> HoldKeyAsync(
        long? windowId,
        string key,
        int durationMs = 500,
        bool useScanCode = true,
        string refresh = "none",
        int settleMs = 150,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            await Task.Delay(45, ct).ConfigureAwait(false);
        }

        int clamped = Math.Clamp(durationMs, 30, 15000);
        Input.HoldKey(key, clamped, useScanCode: useScanCode, ct: ct);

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
        return res;
    }

    public async Task<ActionResult> MouseRelativeAsync(
        long? windowId,
        int dx,
        int dy,
        int steps = 12,
        int durationMs = 180,
        string refresh = "none",
        int settleMs = 150,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            await Task.Delay(45, ct).ConfigureAwait(false);
        }

        Input.MoveMouseRelative(dx, dy, steps, durationMs, ct);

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

        int screenX, screenY;
        long? effectiveWinId = windowId;
        if (!string.IsNullOrWhiteSpace(screenshotId))
        {
            var ss = State.GetScreenshot(screenshotId)
                ?? throw new InvalidOperationException($"screenshot_id '{screenshotId}' not found or expired.");
            if (!effectiveWinId.HasValue && ss.WindowId != 0) effectiveWinId = ss.WindowId;
            (screenX, screenY) = ss.ToScreenPoint(x, y);
        }
        else if (effectiveWinId.HasValue)
        {
            var win = Windows.GetWindow(effectiveWinId.Value);
            screenX = win.X + (int)Math.Round(x);
            screenY = win.Y + (int)Math.Round(y);
        }
        else
        {
            screenX = (int)Math.Round(x);
            screenY = (int)Math.Round(y);
        }

        if (effectiveWinId.HasValue && effectiveWinId.Value != 0)
        {
            Windows.ActivateWindow(effectiveWinId.Value);
            await Task.Delay(40, ct).ConfigureAwait(false);
            var occ = Windows.InspectPointOcclusion(effectiveWinId.Value, screenX, screenY);
            if (occ.IsScreenCurtain)
                throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occ, "scroll", hasElementIndex: false));
        }

        Input.Scroll(screenX, screenY, scrollX, scrollY);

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

        int sx1, sy1, sx2, sy2;
        long? effectiveWinId = windowId;
        if (!string.IsNullOrWhiteSpace(screenshotId))
        {
            var ss = State.GetScreenshot(screenshotId)
                ?? throw new InvalidOperationException($"screenshot_id '{screenshotId}' not found or expired.");
            if (!effectiveWinId.HasValue && ss.WindowId != 0) effectiveWinId = ss.WindowId;
            (sx1, sy1) = ss.ToScreenPoint(fromX, fromY);
            (sx2, sy2) = ss.ToScreenPoint(toX, toY);
        }
        else if (effectiveWinId.HasValue)
        {
            var win = Windows.GetWindow(effectiveWinId.Value);
            sx1 = win.X + (int)Math.Round(fromX);
            sy1 = win.Y + (int)Math.Round(fromY);
            sx2 = win.X + (int)Math.Round(toX);
            sy2 = win.Y + (int)Math.Round(toY);
        }
        else
        {
            sx1 = (int)Math.Round(fromX);
            sy1 = (int)Math.Round(fromY);
            sx2 = (int)Math.Round(toX);
            sy2 = (int)Math.Round(toY);
        }

        if (effectiveWinId.HasValue && effectiveWinId.Value != 0)
        {
            Windows.ActivateWindow(effectiveWinId.Value);
            await Task.Delay(50, ct).ConfigureAwait(false);
            var occ = Windows.InspectPointOcclusion(effectiveWinId.Value, sx1, sy1);
            if (occ.IsScreenCurtain)
                throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occ, "drag", hasElementIndex: false));
        }

        Input.Drag(sx1, sy1, sx2, sy2, button, durationMs, ct);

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
        return res;
    }

    public async Task<ActionResult> PerformSecondaryActionAsync(
        long windowId,
        int elementIndex,
        string action,
        string refresh = "none",
        int settleMs = 180,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        EnsureDesktopUnlocked();

        var cached = State.GetElement(windowId, elementIndex, out var err);
        if (cached == null)
            throw new InvalidOperationException(err ?? "Element not found.");

        Windows.ActivateWindow(windowId);
        await Task.Delay(40, ct).ConfigureAwait(false);

        string outcome = Uia.PerformSecondaryAction(cached, action, Input);

        var res = new ActionResult
        {
            Action = "secondary_action",
            Details = new Dictionary<string, object?>
            {
                ["windowId"] = windowId,
                ["element"] = $"[{cached.Index}] {cached.ControlType} \"{cached.Name}\"",
                ["requestedAction"] = action,
                ["outcome"] = outcome
            }
        };
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
        return res;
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

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        int executed = 0;
        foreach (var node in steps)
        {
            ct.ThrowIfCancellationRequested();
            if (node is not JsonObject step) continue;
            string type = (step["type"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
            switch (type)
            {
                case "press_key" or "key":
                {
                    string key = step["key"]?.GetValue<string>() ?? throw new ArgumentException("press_key step requires 'key'");
                    int rep = step["repeat"] != null ? Convert.ToInt32(step["repeat"]!.GetValue<double>()) : 1;
                    int hold = step["hold_ms"] != null ? Convert.ToInt32(step["hold_ms"]!.GetValue<double>()) : (defaultScanCode ? 65 : 20);
                    bool sc = step["scancode"] != null ? step["scancode"]!.GetValue<bool>() : defaultScanCode;
                    int gap = step["interval_ms"] != null ? Convert.ToInt32(step["interval_ms"]!.GetValue<double>()) : 50;
                    for (int i = 0; i < Math.Clamp(rep, 1, 30); i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        Input.PressKey(key, holdMs: hold, useScanCode: sc, ct: ct);
                        if (i + 1 < rep) await Task.Delay(Math.Clamp(gap, 10, 2000), ct).ConfigureAwait(false);
                    }
                    break;
                }
                case "hold_key" or "hold":
                {
                    string key = step["key"]?.GetValue<string>() ?? throw new ArgumentException("hold_key step requires 'key'");
                    int dur = step["duration_ms"] != null ? Convert.ToInt32(step["duration_ms"]!.GetValue<double>()) : 500;
                    bool sc = step["scancode"] != null ? step["scancode"]!.GetValue<bool>() : defaultScanCode;
                    Input.HoldKey(key, dur, useScanCode: sc, ct: ct);
                    break;
                }
                case "mouse_relative" or "look":
                {
                    int dx = step["dx"] != null ? Convert.ToInt32(step["dx"]!.GetValue<double>()) : 0;
                    int dy = step["dy"] != null ? Convert.ToInt32(step["dy"]!.GetValue<double>()) : 0;
                    int st = step["steps"] != null ? Convert.ToInt32(step["steps"]!.GetValue<double>()) : 12;
                    int dur = step["duration_ms"] != null ? Convert.ToInt32(step["duration_ms"]!.GetValue<double>()) : 180;
                    Input.MoveMouseRelative(dx, dy, st, dur, ct);
                    break;
                }
                case "click":
                {
                    double? x = step["x"]?.GetValue<double>();
                    double? y = step["y"]?.GetValue<double>();
                    int? idx = step["element_index"] != null ? Convert.ToInt32(step["element_index"]!.GetValue<double>()) : null;
                    string? ssId = step["screenshot_id"]?.GetValue<string>();
                    string btn = step["button"]?.GetValue<string>() ?? "left";
                    int cnt = step["click_count"] != null ? Convert.ToInt32(step["click_count"]!.GetValue<double>()) : 1;
                    await ClickAsync(windowId, idx, x, y, ssId, btn, cnt, null, "none", 0, ct).ConfigureAwait(false);
                    break;
                }
                case "type":
                {
                    string text = step["text"]?.GetValue<string>() ?? "";
                    bool enter = step["press_enter"]?.GetValue<bool>() ?? false;
                    Input.TypeText(text, "auto", false, enter, ct);
                    break;
                }
                case "wait" or "sleep":
                {
                    int ms = step["ms"] != null ? Convert.ToInt32(step["ms"]!.GetValue<double>()) : 200;
                    await Task.Delay(Math.Clamp(ms, 0, 10000), ct).ConfigureAwait(false);
                    break;
                }
                default:
                    throw new ArgumentException($"Unknown sequence step type '{type}'. Supported: press_key, hold_key, mouse_relative, click, type, wait.");
            }
            executed++;
        }

        var res = new ActionResult
        {
            Action = "sequence",
            Details = new Dictionary<string, object?>
            {
                ["windowId"] = windowId,
                ["stepsExecuted"] = executed
            }
        };
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs, ct).ConfigureAwait(false);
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
        string extra = operation.Equals("scroll", StringComparison.OrdinalIgnoreCase)
            ? "Use computer_secondary_action('Scroll Down'/'Scroll Up') or keyboard navigation (PageDown/Arrow keys), or ego-browser / scripts/cdp_helper.py for web pages."
            : hasElementIndex
                ? "This element did not expose a direct UIA Invoke/Toggle/Select/Expand pattern; use computer_secondary_action('Focus') + keyboard (Tab/Enter/Space), computer_set_value, or ego-browser / scripts/cdp_helper.py for web pages."
                : "Use computer_click with element_index (auto-uses UIA semantic actions), computer_secondary_action, computer_set_value, keyboard navigation (Focus + Tab/Enter/Space), or ego-browser / scripts/cdp_helper.py for web pages.";

        return $"Sense Reader Screen Curtain ({proc}, hwnd={hit.ActualWindowId}, class='{hit.ActualClassName}') is active and blocks physical mouse {operation}. " +
               "Screen Curtain is a privacy feature that blacks out the physical monitor — it is NOT a transparent overlay. " +
               extra + " Never disable Screen Curtain (Ctrl+Alt+\\) without explicit user permission.";
    }

    private static string BuildOccludedPointMessage(WindowManager.PointOcclusionInfo hit, int screenX, int screenY)
    {
        string procPart = string.IsNullOrWhiteSpace(hit.ActualProcessName) ? "" : $", process='{hit.ActualProcessName}'";
        string clsPart = string.IsNullOrWhiteSpace(hit.ActualClassName) ? "" : $", class='{hit.ActualClassName}'";
        return $"Target point ({screenX}, {screenY}) is occluded by another window (id={hit.ActualWindowId}, title='{hit.ActualTitle}'{procPart}{clsPart}). " +
               "Call computer_activate_window or computer_list_windows to inspect modals/overlays, refresh state, and retry.";
    }

    private WindowManager.PointOcclusionInfo CheckPointOcclusion(long targetWindowId, int screenX, int screenY)
    {
        var occ = Windows.InspectPointOcclusion(targetWindowId, screenX, screenY);
        if (occ.IsTarget || occ.IsScreenCurtain)
            return occ;

        Windows.ActivateWindow(targetWindowId);
        Thread.Sleep(90);
        return Windows.InspectPointOcclusion(targetWindowId, screenX, screenY);
    }

    private void EnsurePointNotOccluded(long targetWindowId, int screenX, int screenY)
    {
        var occ = CheckPointOcclusion(targetWindowId, screenX, screenY);
        if (occ.IsTarget)
            return;

        if (occ.IsScreenCurtain)
            throw new InvalidOperationException(BuildScreenCurtainBlockedMessage(occ, "click", hasElementIndex: false));

        throw new InvalidOperationException(BuildOccludedPointMessage(occ, screenX, screenY));
    }

    private async Task<WindowStateResult?> MaybeRefreshAsync(
        long? windowId,
        string refresh,
        int settleMs,
        CancellationToken ct = default)
    {
        string mode = (refresh ?? "none").Trim().ToLowerInvariant();
        if (mode is "" or "none" or "false") return null;

        await Task.Delay(Math.Clamp(settleMs, 30, 3000), ct).ConfigureAwait(false);
        bool incShot = mode is "screenshot" or "both" or "true";
        bool incText = mode is "text" or "both" or "true";
        return await GetWindowStateAsync(windowId, includeScreenshot: incShot, includeText: incText, ct: ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        Capture.Dispose();
    }
}
