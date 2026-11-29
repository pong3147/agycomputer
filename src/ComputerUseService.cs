using System.Diagnostics;
using System.Text.Json;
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
        bool preferWgc = true)
    {
        var warnings = new List<string>();
        if (Windows.IsDesktopLocked())
            warnings.Add("Windows desktop appears locked; screenshots may fail until unlocked.");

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
            var (info, elemMap) = Uia.CaptureWindowAccessibility(win, Math.Clamp(maxElements, 20, 1000));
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
                    annotateElements: annotateList, outputPath: null, preferWgc: preferWgc).ConfigureAwait(false);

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
                        var (popShot, popCached) = await Capture.CaptureWindowAsync(
                            p, State, maxWidth: maxWidth, zIndex: z++, isPopup: true,
                            annotateElements: null, outputPath: null, preferWgc: false).ConfigureAwait(false);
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
        if (includeOcr && screenshots.Count > 0 && screenshots[0].ImageBytes != null)
        {
            ocrLines = await Capture.RunWindowsOcrAsync(screenshots[0].ImageBytes!).ConfigureAwait(false);
        }

        return new WindowStateResult
        {
            Status = "ok",
            ObservationId = obsId,
            Window = win,
            Accessibility = a11yInfo,
            Screenshots = screenshots,
            Ocr = ocrLines,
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
        bool preferWgc = true)
    {
        var win = windowId.HasValue
            ? Windows.GetWindow(windowId.Value)
            : Windows.GetForegroundWindowInfo();

        if (win.IsMinimized)
            throw new InvalidOperationException($"Window {win.Id} ('{win.Title}') is minimized. Call computer_activate_window first.");

        return await Capture.CaptureRegionAsync(
            win, State, region, x, y, width, height, zoom, includeOcr, preferWgc).ConfigureAwait(false);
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
        int settleMs = 180)
    {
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
            Thread.Sleep(50);

            (screenX, screenY) = Uia.GetElementClickPoint(cached);
            targetMode = "element_index";

            EnsurePointNotOccluded(effectiveWinId.Value, screenX, screenY);
            Input.Click(screenX, screenY, button, clickCount, modifiers);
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
                Thread.Sleep(50);
                EnsurePointNotOccluded(effectiveWinId.Value, screenX, screenY);
            }

            Input.Click(screenX, screenY, button, clickCount, modifiers);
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

        res.RefreshedState = await MaybeRefreshAsync(effectiveWinId, refresh, settleMs).ConfigureAwait(false);
        return res;
    }

    public async Task<ActionResult> SetValueAsync(
        long windowId,
        int elementIndex,
        string value,
        string refresh = "none",
        int settleMs = 180)
    {
        EnsureDesktopUnlocked();

        var cached = State.GetElement(windowId, elementIndex, out var err);
        if (cached == null)
            throw new InvalidOperationException(err ?? "Element not found.");

        Windows.ActivateWindow(windowId);
        Thread.Sleep(40);

        string method;
        if (!Uia.TrySetValue(cached, value, out method))
        {
            var (sx, sy) = Uia.GetElementClickPoint(cached);
            EnsurePointNotOccluded(windowId, sx, sy);
            Input.Click(sx, sy, "left", 1, null);
            Thread.Sleep(60);
            string typeMethod = Input.TypeText(value, method: "auto", clearFirst: true, pressEnter: false);
            method = $"click_and_type({typeMethod})";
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
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs).ConfigureAwait(false);
        return res;
    }

    public async Task<ActionResult> TypeTextAsync(
        long? windowId,
        string text,
        string method = "auto",
        bool clearFirst = false,
        bool pressEnter = false,
        string refresh = "none",
        int settleMs = 180)
    {
        EnsureDesktopUnlocked();

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            Thread.Sleep(50);
        }

        string usedMethod = Input.TypeText(text, method: method, clearFirst: clearFirst, pressEnter: pressEnter);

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
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs).ConfigureAwait(false);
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
        int settleMs = 180)
    {
        EnsureDesktopUnlocked();

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            Thread.Sleep(45);
        }

        int reps = Math.Clamp(repeat, 1, 50);
        int gap = Math.Clamp(intervalMs, 10, 2000);
        for (int i = 0; i < reps; i++)
        {
            Input.PressKey(key, holdMs: holdMs, useScanCode: useScanCode);
            if (i + 1 < reps) Thread.Sleep(gap);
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
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs).ConfigureAwait(false);
        return res;
    }

    public async Task<ActionResult> HoldKeyAsync(
        long? windowId,
        string key,
        int durationMs = 500,
        bool useScanCode = true,
        string refresh = "none",
        int settleMs = 150)
    {
        EnsureDesktopUnlocked();

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            Thread.Sleep(45);
        }

        int clamped = Math.Clamp(durationMs, 30, 15000);
        Input.HoldKey(key, clamped, useScanCode: useScanCode);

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
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs).ConfigureAwait(false);
        return res;
    }

    public async Task<ActionResult> MouseRelativeAsync(
        long? windowId,
        int dx,
        int dy,
        int steps = 12,
        int durationMs = 180,
        string refresh = "none",
        int settleMs = 150)
    {
        EnsureDesktopUnlocked();

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            Thread.Sleep(45);
        }

        Input.MoveMouseRelative(dx, dy, steps, durationMs);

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
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs).ConfigureAwait(false);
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
        int settleMs = 180)
    {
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
            Thread.Sleep(40);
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
        res.RefreshedState = await MaybeRefreshAsync(effectiveWinId, refresh, settleMs).ConfigureAwait(false);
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
        int settleMs = 180)
    {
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
            Thread.Sleep(50);
        }

        Input.Drag(sx1, sy1, sx2, sy2, button, durationMs);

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
        res.RefreshedState = await MaybeRefreshAsync(effectiveWinId, refresh, settleMs).ConfigureAwait(false);
        return res;
    }

    public async Task<ActionResult> PerformSecondaryActionAsync(
        long windowId,
        int elementIndex,
        string action,
        string refresh = "none",
        int settleMs = 180)
    {
        EnsureDesktopUnlocked();

        var cached = State.GetElement(windowId, elementIndex, out var err);
        if (cached == null)
            throw new InvalidOperationException(err ?? "Element not found.");

        Windows.ActivateWindow(windowId);
        Thread.Sleep(40);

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
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs).ConfigureAwait(false);
        return res;
    }

    public async Task<ActionResult> ExecuteSequenceAsync(
        long? windowId,
        JsonArray steps,
        bool defaultScanCode = true,
        string refresh = "screenshot",
        int settleMs = 180)
    {
        EnsureDesktopUnlocked();
        if (steps == null || steps.Count == 0)
            throw new ArgumentException("steps array must contain at least one action.");

        if (windowId.HasValue)
        {
            Windows.ActivateWindow(windowId.Value);
            Thread.Sleep(50);
        }

        int executed = 0;
        foreach (var node in steps)
        {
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
                        Input.PressKey(key, holdMs: hold, useScanCode: sc);
                        if (i + 1 < rep) Thread.Sleep(Math.Clamp(gap, 10, 2000));
                    }
                    break;
                }
                case "hold_key" or "hold":
                {
                    string key = step["key"]?.GetValue<string>() ?? throw new ArgumentException("hold_key step requires 'key'");
                    int dur = step["duration_ms"] != null ? Convert.ToInt32(step["duration_ms"]!.GetValue<double>()) : 500;
                    bool sc = step["scancode"] != null ? step["scancode"]!.GetValue<bool>() : defaultScanCode;
                    Input.HoldKey(key, dur, useScanCode: sc);
                    break;
                }
                case "mouse_relative" or "look":
                {
                    int dx = step["dx"] != null ? Convert.ToInt32(step["dx"]!.GetValue<double>()) : 0;
                    int dy = step["dy"] != null ? Convert.ToInt32(step["dy"]!.GetValue<double>()) : 0;
                    int st = step["steps"] != null ? Convert.ToInt32(step["steps"]!.GetValue<double>()) : 12;
                    int dur = step["duration_ms"] != null ? Convert.ToInt32(step["duration_ms"]!.GetValue<double>()) : 180;
                    Input.MoveMouseRelative(dx, dy, st, dur);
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
                    await ClickAsync(windowId, idx, x, y, ssId, btn, cnt, null, "none", 0).ConfigureAwait(false);
                    break;
                }
                case "type":
                {
                    string text = step["text"]?.GetValue<string>() ?? "";
                    bool enter = step["press_enter"]?.GetValue<bool>() ?? false;
                    Input.TypeText(text, "auto", false, enter);
                    break;
                }
                case "wait" or "sleep":
                {
                    int ms = step["ms"] != null ? Convert.ToInt32(step["ms"]!.GetValue<double>()) : 200;
                    Thread.Sleep(Math.Clamp(ms, 0, 10000));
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
        res.RefreshedState = await MaybeRefreshAsync(windowId, refresh, settleMs).ConfigureAwait(false);
        return res;
    }

    public Dictionary<string, object?> WaitFor(int ms = 500, string? waitForWindowTitle = null, int timeoutMs = 5000)
    {
        if (!string.IsNullOrWhiteSpace(waitForWindowTitle))
        {
            var sw = Stopwatch.StartNew();
            int cap = Math.Clamp(timeoutMs, 200, 30000);
            while (sw.ElapsedMilliseconds < cap)
            {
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
                Thread.Sleep(200);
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
        Thread.Sleep(clamped);
        return new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["waitedMs"] = clamped
        };
    }

    private void EnsurePointNotOccluded(long targetWindowId, int screenX, int screenY)
    {
        if (Windows.IsPointOnTargetWindow(targetWindowId, screenX, screenY, out long hitId, out string hitTitle))
            return;

        Windows.ActivateWindow(targetWindowId);
        Thread.Sleep(90);

        if (!Windows.IsPointOnTargetWindow(targetWindowId, screenX, screenY, out hitId, out hitTitle))
        {
            throw new InvalidOperationException(
                $"Target point ({screenX}, {screenY}) is occluded by another window (id={hitId}, title='{hitTitle}'). " +
                "Call computer_activate_window or computer_list_windows to inspect modals/overlays, refresh state, and retry.");
        }
    }

    private async Task<WindowStateResult?> MaybeRefreshAsync(long? windowId, string refresh, int settleMs)
    {
        string mode = (refresh ?? "none").Trim().ToLowerInvariant();
        if (mode is "" or "none" or "false") return null;

        Thread.Sleep(Math.Clamp(settleMs, 30, 3000));
        bool incShot = mode is "screenshot" or "both" or "true";
        bool incText = mode is "text" or "both" or "true";
        return await GetWindowStateAsync(windowId, includeScreenshot: incShot, includeText: incText).ConfigureAwait(false);
    }

    public void Dispose()
    {
        Capture.Dispose();
    }
}
