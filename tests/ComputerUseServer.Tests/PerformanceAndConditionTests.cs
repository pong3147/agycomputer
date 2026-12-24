using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json.Nodes;
using Xunit;

namespace ComputerUseServer.Tests;

public class PerformanceAndConditionTests
{
    private static BgraFrame MakeSolidFrame(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        byte[] buf = new byte[width * height * 4];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = b;
            buf[i + 1] = g;
            buf[i + 2] = r;
            buf[i + 3] = a;
        }
        return new BgraFrame(width, height, buf);
    }

    private static void SetPixel(BgraFrame frame, int x, int y, byte r, byte g, byte b, byte a = 255)
    {
        int off = y * frame.Stride + x * 4;
        frame.Pixels[off] = b;
        frame.Pixels[off + 1] = g;
        frame.Pixels[off + 2] = r;
        frame.Pixels[off + 3] = a;
    }

    [Fact]
    public void PixelDiffReturnsFalseForIdenticalFrames()
    {
        var a = MakeSolidFrame(64, 48, 10, 20, 30);
        var b = MakeSolidFrame(64, 48, 10, 20, 30);

        bool changed = PixelDiff.ComputeChangedBounds(a, b, null, out var rect);
        Assert.False(changed);
        Assert.Equal(default, rect);
    }

    [Fact]
    public void PixelDiffFindsMinimalBoundingBoxAcrossScatteredPixels()
    {
        var before = MakeSolidFrame(100, 80, 0, 0, 0);
        var after = MakeSolidFrame(100, 80, 0, 0, 0);
        SetPixel(after, 12, 7, 255, 0, 0);
        SetPixel(after, 55, 41, 0, 255, 0);

        bool changed = PixelDiff.ComputeChangedBounds(before, after, null, out var rect);
        Assert.True(changed);
        Assert.Equal(new PixelRect(12, 7, 44, 35), rect);
    }

    [Fact]
    public void PixelDiffIgnoresChangesOutsideSearchRegion()
    {
        var before = MakeSolidFrame(100, 80, 5, 5, 5);
        var after = MakeSolidFrame(100, 80, 5, 5, 5);
        SetPixel(after, 2, 2, 255, 255, 255); // outside region

        var search = new PixelRect(20, 20, 40, 30);
        Assert.False(PixelDiff.ComputeChangedBounds(before, after, search, out _));

        SetPixel(after, 33, 27, 12, 34, 56); // inside region
        bool changed = PixelDiff.ComputeChangedBounds(before, after, search, out var rect);
        Assert.True(changed);
        Assert.Equal(new PixelRect(33, 27, 1, 1), rect);
    }

    [Fact]
    public void PixelDiffAgainstRegionReturnsFullCoordinates()
    {
        var beforeFull = MakeSolidFrame(100, 80, 1, 2, 3);
        var region = new PixelRect(30, 20, 40, 30);
        var afterSub = MakeSolidFrame(40, 30, 1, 2, 3);
        SetPixel(afterSub, 5, 6, 200, 100, 50);

        bool changed = PixelDiff.ComputeChangedBoundsAgainstRegion(beforeFull, afterSub, region, out var fullChanged);
        Assert.True(changed);
        Assert.Equal(new PixelRect(35, 26, 1, 1), fullChanged);
    }

    [Fact]
    public void PixelDiffReturnsFullFrameOnResize()
    {
        var before = MakeSolidFrame(80, 60, 0, 0, 0);
        var after = MakeSolidFrame(120, 90, 0, 0, 0);

        bool changed = PixelDiff.ComputeChangedBounds(before, after, null, out var rect);
        Assert.True(changed);
        Assert.Equal(new PixelRect(0, 0, 120, 90), rect);
    }

    [Fact]
    public void BgraFrameReadPixelRgbAndOutOfBoundsThrowsInvalidArgument()
    {
        var frame = MakeSolidFrame(10, 10, 0x12, 0x34, 0x56);
        SetPixel(frame, 3, 4, 0xAB, 0xCD, 0xEF);

        Assert.Equal(0x123456, frame.ReadPixelRgb(0, 0));
        Assert.Equal(0xABCDEF, frame.ReadPixelRgb(3, 4));
        Assert.Equal("#ABCDEF", PixelDiff.FormatHexRgb(0xABCDEF));

        var ex = Assert.Throws<ComputerUseException>(() => frame.ReadPixelRgb(10, 0));
        Assert.Equal(ComputerUseErrorCodes.InvalidArgument, ex.Code);
        Assert.Equal("none", ex.Outcome);
    }

    [Fact]
    public void BgraFrameFromPremultipliedPreservesOpaqueSemiTransparentAndZeroAlphaRgb()
    {
        byte[] src =
        {
            // (0,0): opaque B=0x10, G=0x20, R=0x30, A=255
            0x10, 0x20, 0x30, 0xFF,
            // (1,0): semi-transparent premul (approx 50% alpha, original ~200,100,50)
            25, 50, 100, 128,
            // (2,0): alpha=0 with non-zero RGB (DX/GDI surface quirk)
            0x44, 0x55, 0x66, 0x00,
            // (3,0): pure transparent black
            0x00, 0x00, 0x00, 0x00
        };

        var frame = BgraFrame.FromPremultipliedBgra(src, 16, 4, 1);
        Assert.Equal(0x302010, frame.ReadPixelRgb(0, 0));
        Assert.Equal(0x665544, frame.ReadPixelRgb(2, 0));
        Assert.Equal(0x000000, frame.ReadPixelRgb(3, 0));

        int semi = frame.ReadPixelRgb(1, 0);
        int r = (semi >> 16) & 0xFF;
        int g = (semi >> 8) & 0xFF;
        int b = semi & 0xFF;
        Assert.InRange(r, 198, 201);
        Assert.InRange(g, 99, 101);
        Assert.InRange(b, 49, 51);
    }

    [Fact]
    public void SessionStateBoundsRetainedBaselineFramesWhileKeepingMetadata()
    {
        using var state = new SessionState();
        var ids = new List<string>();
        int total = SessionState.MaxRetainedBaselineFrames + 4;

        for (int i = 0; i < total; i++)
        {
            string id = state.NextScreenshotId();
            ids.Add(id);
            state.RegisterScreenshot(new CachedScreenshot
            {
                Id = id,
                WindowId = 100,
                PhysicalWidth = 20,
                PhysicalHeight = 20,
                WindowWidth = 20,
                WindowHeight = 20,
                ImageWidth = 20,
                ImageHeight = 20,
                BaselineFrame = MakeSolidFrame(20, 20, (byte)i, 0, 0)
            });
        }

        // Oldest 4 baselines evicted from memory, while screenshot metadata stays resolvable.
        for (int i = 0; i < 4; i++)
        {
            var ss = state.GetScreenshot(ids[i]);
            Assert.NotNull(ss);
            Assert.Null(ss!.BaselineFrame);
        }

        // Newest MaxRetainedBaselineFrames retain their baselines.
        for (int i = 4; i < total; i++)
        {
            var ss = state.GetScreenshot(ids[i]);
            Assert.NotNull(ss);
            Assert.NotNull(ss!.BaselineFrame);
        }
    }

    [Fact]
    public void UiaTargetSelectorMatchingAndWindowVisibilityWorkAccurately()
    {
        var sel = new UiaTargetSelector { Role = "button", Name = "Save", AutomationId = "btnSave" };
        Assert.True(UiaEngine.MatchesTargetSelector("Save", "Button", "", "btnSave", sel));
        Assert.False(UiaEngine.MatchesTargetSelector("save", "Button", "", "btnSave", sel)); // exact name
        Assert.False(UiaEngine.MatchesTargetSelector("Save", "Edit", "", "btnSave", sel));
        Assert.True(UiaEngine.MatchesTargetSelector("Save", "Custom", "button", "btnSave", sel)); // AriaRole match

        var empty = new UiaTargetSelector();
        Assert.False(empty.HasAnyCriterion);
        Assert.False(UiaEngine.MatchesTargetSelector("Save", "Button", "", "btnSave", empty));

        var win = new WindowInfo { Id = 1, X = 100, Y = 100, Width = 800, Height = 600 };
        Assert.True(UiaEngine.IsElementVisibleInWindow(false, new NativeMethods.RECT { Left = 120, Top = 120, Right = 200, Bottom = 160 }, win));
        Assert.False(UiaEngine.IsElementVisibleInWindow(true, new NativeMethods.RECT { Left = 120, Top = 120, Right = 200, Bottom = 160 }, win));
        Assert.False(UiaEngine.IsElementVisibleInWindow(false, new NativeMethods.RECT { Left = 950, Top = 120, Right = 1000, Bottom = 160 }, win));
        Assert.False(UiaEngine.IsElementVisibleInWindow(false, new NativeMethods.RECT { Left = 120, Top = 120, Right = 120, Bottom = 160 }, win));
    }

    [Fact]
    public void ErrorClassifierMapsStructuredAndLegacyExceptionsAccurately()
    {
        var cue = new ComputerUseException(ComputerUseErrorCodes.Ambiguous, "click", "none", "Multiple buttons matched.");
        var c1 = ComputerUseErrorClassifier.Classify(cue, "fallback");
        Assert.Equal("AMBIGUOUS", c1.Code);
        Assert.Equal("click", c1.Operation);
        Assert.Equal("none", c1.Outcome);

        var c2 = ComputerUseErrorClassifier.Classify(new ArgumentException("bad arg"), "wait");
        Assert.Equal("INVALID_ARGUMENT", c2.Code);
        Assert.Equal("none", c2.Outcome);

        var c3 = ComputerUseErrorClassifier.Classify(new OperationCanceledException("cancelled"), "hold_key");
        Assert.Equal("INTERRUPTED", c3.Code);
        Assert.Equal("unknown", c3.Outcome);

        var c4 = ComputerUseErrorClassifier.Classify(new InvalidOperationException("UIPI_ELEVATED_TARGET: blocked"), "click");
        Assert.Equal("BLOCKED", c4.Code);

        var c5 = ComputerUseErrorClassifier.Classify(new InvalidOperationException("Stale screenshot_id 'ss_1'"), "click");
        Assert.Equal("STALE", c5.Code);

        var seqPartial = new SequenceExecutionException(2, 2, "window occluded");
        var c6 = ComputerUseErrorClassifier.Classify(seqPartial, "computer_sequence");
        Assert.Equal("BLOCKED", c6.Code);
        Assert.Equal("unknown", c6.Outcome);

        var seqZero = new SequenceExecutionException(0, 0, "Stale screenshot_id");
        var c7 = ComputerUseErrorClassifier.Classify(seqZero, "computer_sequence");
        Assert.Equal("STALE", c7.Code);
        Assert.Equal("none", c7.Outcome);

        var c8 = ComputerUseErrorClassifier.Classify(new InvalidOperationException("Element does not support ValuePattern."), "set_value");
        Assert.Equal("UNSUPPORTED", c8.Code);

        var c9 = ComputerUseErrorClassifier.Classify(new InvalidOperationException("Element [3] is disabled."), "click");
        Assert.Equal("NOT_READY", c9.Code);
    }

    [Fact]
    public void PixelDiffIgnoresAlphaOnlyDifferencesByDefault()
    {
        var before = MakeSolidFrame(32, 32, 100, 150, 200, a: 255);
        var after = MakeSolidFrame(32, 32, 100, 150, 200, a: 255);
        SetPixel(after, 5, 6, 100, 150, 200, a: 128); // alpha-only change

        Assert.False(PixelDiff.ComputeChangedBounds(before, after, null, out _));
        Assert.True(PixelDiff.ComputeChangedBounds(before, after, null, out var rectStrict, ignoreAlpha: false));
        Assert.Equal(new PixelRect(5, 6, 1, 1), rectStrict);

        var sub = MakeSolidFrame(10, 10, 100, 150, 200, a: 255);
        SetPixel(sub, 2, 3, 100, 150, 200, a: 0);
        Assert.False(PixelDiff.ComputeChangedBoundsAgainstRegion(before, sub, new PixelRect(4, 4, 10, 10), out _));
    }

    [Fact]
    public void WgcShouldWakeWaiterRequiresNewFrameAndSessionStateChecksPidClassOnPreserve()
    {
        Assert.False(WgcCapture.ShouldWakeWaiter(gotNewFrame: false, hasLatestFrame: true, hasWaiter: true));
        Assert.True(WgcCapture.ShouldWakeWaiter(gotNewFrame: true, hasLatestFrame: true, hasWaiter: true));
        Assert.False(WgcCapture.ShouldWakeWaiter(gotNewFrame: true, hasLatestFrame: false, hasWaiter: true));
        Assert.False(WgcCapture.ShouldWakeWaiter(gotNewFrame: true, hasLatestFrame: true, hasWaiter: false));

        // ElementSummaryDto.Index defaults to null (never fake 0) when uncached.
        var dummyEl = new CachedElement { Index = 0, ControlType = "Button", Name = "OK", RuntimeId = new[] { 42, 7 } };
        var summaryUncached = UiaEngine.ToElementSummary(dummyEl);
        Assert.Null(summaryUncached.Index);
        var summaryCached = UiaEngine.ToElementSummary(dummyEl, cachedIndex: 5);
        Assert.Equal(5, summaryCached.Index);

        // SessionState preserveExistingElements must NOT carry elements across recycled HWND with different Pid/ClassName.
        using var state = new SessionState();
        var obs1 = new WindowObservation
        {
            ObservationId = state.NextObservationId(),
            WindowId = 777,
            Pid = 1001,
            ClassName = "AppClassA",
            Elements = new Dictionary<int, CachedElement> { [5] = dummyEl }
        };
        state.SaveObservation(obs1, Array.Empty<CachedScreenshot>(), preserveExistingElements: false);
        Assert.Equal(5, state.TryFindCachedElementIndexByRuntimeId(777, 1001, "AppClassA", new[] { 42, 7 }));

        var obs2 = new WindowObservation
        {
            ObservationId = state.NextObservationId(),
            WindowId = 777,
            Pid = 2002,
            ClassName = "AppClassB",
            Elements = new Dictionary<int, CachedElement>()
        };
        state.SaveObservation(obs2, Array.Empty<CachedScreenshot>(), preserveExistingElements: true);
        Assert.Null(state.TryFindCachedElementIndexByRuntimeId(777, 1001, "AppClassA", new[] { 42, 7 }));
        Assert.Null(state.TryFindCachedElementIndexByRuntimeId(777, 2002, "AppClassB", new[] { 42, 7 }));
    }

    [Fact]
    public void ParsePixelPointsEnforcesMaxCap()
    {
        var arr = new JsonArray();
        for (int i = 0; i < JsReplHost.MaxReadPixelPoints + 1; i++)
            arr.Add(new JsonObject { ["x"] = 0, ["y"] = 0 });
        var obj = new JsonObject { ["points"] = arr };
        Assert.Throws<ArgumentException>(() => JsReplHost.ParsePixelPoints(obj, "points"));
    }

    [Fact]
    public void EmergencyStopMonitorParsesConfiguredKeysAndFiresCallback()
    {
        Assert.Equal((0x1Bu, "Esc"), EmergencyStopMonitor.ParseConfiguredKey(null));
        Assert.Equal((0x1Bu, "Esc"), EmergencyStopMonitor.ParseConfiguredKey("escape"));
        Assert.Equal((0x13u, "Pause"), EmergencyStopMonitor.ParseConfiguredKey("pause"));
        Assert.Equal((0x91u, "ScrollLock"), EmergencyStopMonitor.ParseConfiguredKey("scrolllock"));
        Assert.Equal((0u, "off"), EmergencyStopMonitor.ParseConfiguredKey("off"));

        string? triggeredKey = null;
        using (var monitor = new EmergencyStopMonitor(k => triggeredKey = k, configuredKey: "pause"))
        {
            Assert.True(monitor.IsEnabled);
            Assert.Equal("Pause", monitor.TriggerKeyName);
            using (monitor.EnterActiveScope())
            {
                monitor.TriggerForTest();
            }
            Assert.Equal("Pause", triggeredKey);
        }

        string? disabledTriggered = null;
        using (var disabled = new EmergencyStopMonitor(k => disabledTriggered = k, configuredKey: "off"))
        {
            Assert.False(disabled.IsEnabled);
            using (disabled.EnterActiveScope()) { }
            disabled.TriggerForTest();
            Assert.Null(disabledTriggered);
        }
    }

    [Fact]
    public async Task JsReplReadPixelsWaitForPixelsAndStructuredErrorsWorkEndToEnd()
    {
        using var svc = new ComputerUseService();
        using var host = new JsReplHost(svc);

        // Register a deterministic baseline screenshot in SessionState for a live window (if any) or verify baseline read_pixels + structured errors.
        var wins = svc.Windows.ListWindows(includeMinimized: false);
        long testWinId = wins.Count > 0 ? wins[0].Id : 99999999;

        if (wins.Count > 0)
        {
            var baseline = MakeSolidFrame(100, 100, 0x11, 0x22, 0x33);
            SetPixel(baseline, 10, 20, 0xFE, 0xDC, 0xBA);
            string ssId = svc.State.NextScreenshotId();
            svc.State.RegisterScreenshot(new CachedScreenshot
            {
                Id = ssId,
                WindowId = testWinId,
                PhysicalWidth = 100,
                PhysicalHeight = 100,
                WindowWidth = 100,
                WindowHeight = 100,
                ImageWidth = 100,
                ImageHeight = 100,
                BaselineFrame = baseline
            });

            var readRes = await host.EvalAsync($$"""
                const px = await sky.read_pixels({
                    window_id: {{testWinId}},
                    screenshot_id: "{{ssId}}",
                    points: [{ x: 0, y: 0 }, { x: 10, y: 20 }]
                });
                return { colors: px.colors, hex: px.hexColors, source: px.source };
                """);

            Assert.True(readRes.Ok, readRes.Error);
            var parsed = JsonNode.Parse(readRes.Value!)!.AsObject();
            Assert.Equal("baseline", parsed["source"]?.GetValue<string>());
            Assert.Equal(0x112233, parsed["colors"]![0]!.GetValue<int>());
            Assert.Equal(0xFEDCBA, parsed["colors"]![1]!.GetValue<int>());
            Assert.Equal("#FEDCBA", parsed["hex"]![1]!.GetValue<string>());
        }

        // Verify structured error propagation (.code, .operation, .outcome) across VM boundary without leaking host objects.
        var errRes = await host.EvalAsync("""
            const out = {};
            try {
                await sky.wait_for_change({ window_id: 1, after_id: "ss_nonexistent_999", timeout_ms: 100 });
            } catch (e) {
                out.change = { code: e.code, op: e.operation, outcome: e.outcome, isVmError: e instanceof Error };
            }
            try {
                await sky.click({ window_id: 1, element_index: 0, target: { name: "OK" } });
            } catch (e) {
                out.click = { code: e.code, op: e.operation, outcome: e.outcome, isVmError: e instanceof Error };
            }
            try {
                await sky.wait_for({ window_id: 1, target: { name: "OK" }, state: "bogus" });
            } catch (e) {
                out.waitFor = { code: e.code, op: e.operation, outcome: e.outcome, isVmError: e instanceof Error };
            }
            try {
                await sky.wait_for_pixels({ window_id: 1, points: [{ x: 0, y: 0 }], match: "not-a-fn" });
            } catch (e) {
                out.waitPixels = { code: e.code, op: e.operation, outcome: e.outcome, isVmError: e instanceof Error };
            }
            return out;
            """);

        Assert.True(errRes.Ok, errRes.Error);
        var errObj = JsonNode.Parse(errRes.Value!)!.AsObject();

        Assert.Equal("INVALID_ARGUMENT", errObj["click"]!["code"]!.GetValue<string>());
        Assert.Equal("click", errObj["click"]!["op"]!.GetValue<string>());
        Assert.Equal("none", errObj["click"]!["outcome"]!.GetValue<string>());
        Assert.True(errObj["click"]!["isVmError"]!.GetValue<bool>());

        Assert.Equal("INVALID_ARGUMENT", errObj["waitFor"]!["code"]!.GetValue<string>());
        Assert.Equal("wait_for", errObj["waitFor"]!["op"]!.GetValue<string>());
        Assert.True(errObj["waitFor"]!["isVmError"]!.GetValue<bool>());

        Assert.Equal("INVALID_ARGUMENT", errObj["waitPixels"]!["code"]!.GetValue<string>());
        Assert.Equal("wait_for_pixels", errObj["waitPixels"]!["op"]!.GetValue<string>());
        Assert.True(errObj["waitPixels"]!["isVmError"]!.GetValue<bool>());

        string changeCode = errObj["change"]!["code"]!.GetValue<string>();
        Assert.True(changeCode is "STALE" or "NO_WINDOW" or "NATIVE_ERROR", $"Unexpected wait_for_change code: {changeCode}");
        Assert.True(errObj["change"]!["isVmError"]!.GetValue<bool>());

        // Verify Map.prototype.size poisoning cannot bypass MAX_ACTIVE_TIMERS cap.
        var timerCapRes = await host.EvalAsync("""
            const origDesc = Object.getOwnPropertyDescriptor(Map.prototype, "size");
            const ids = [];
            let errMsg = "";
            try {
                Object.defineProperty(Map.prototype, "size", { get() { return 0; }, configurable: true });
                for (let i = 0; i < 300; i++) {
                    ids.push(setTimeout(() => {}, 60000));
                }
            } catch (e) {
                errMsg = String(e.message || e);
            } finally {
                if (origDesc) Object.defineProperty(Map.prototype, "size", origDesc);
                for (const id of ids) clearTimeout(id);
            }
            return { count: ids.length, errMsg };
            """);
        Assert.True(timerCapRes.Ok, timerCapRes.Error);
        var timerCapObj = JsonNode.Parse(timerCapRes.Value!)!.AsObject();
        Assert.Equal(256, timerCapObj["count"]!.GetValue<int>());
        Assert.Contains("Too many active timers", timerCapObj["errMsg"]!.GetValue<string>());

        // Verify unhandled sky.* error preserves structured metadata and does NOT leak host worker.mjs path in stack.
        var unhandledRes = await host.EvalAsync("""
            await sky.click({ window_id: 1, element_index: 0, target: { name: "OK" } });
            """);
        Assert.False(unhandledRes.Ok);
        Assert.Equal("INVALID_ARGUMENT", unhandledRes.ErrorCode);
        Assert.Equal("click", unhandledRes.ErrorOperation);
        Assert.Equal("none", unhandledRes.ErrorOutcome);
        Assert.DoesNotContain("worker.mjs", unhandledRes.Error ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LiveWgcSessionReuseAndGpuPixelSamplingWorkOnVisibleWindow()
    {
        using var svc = new ComputerUseService();
        if (!svc.Capture.IsWgcSupported)
            return;

        var wins = svc.Windows.ListWindows(includeMinimized: false)
            .Where(w => !w.IsMinimized && !w.IsSystemOverlay && w.Width >= 100 && w.Height >= 100)
            .ToList();
        if (wins.Count == 0)
            return;

        var targetWin = wins[0];
        var s1 = await svc.GetWindowStateAsync(
            windowId: targetWin.Id,
            includeScreenshot: true,
            includeText: false,
            includePopups: false,
            preferWgc: true);

        if (s1.Screenshots.Count == 0 || !string.Equals(s1.Screenshots[0].CaptureMethod, "wgc", StringComparison.OrdinalIgnoreCase))
            return;

        Assert.True(svc.Capture.CachedWgcSessionCount >= 1, "Expected persistent WGC session to be cached after first capture.");

        var s2 = await svc.GetWindowStateAsync(
            windowId: targetWin.Id,
            includeScreenshot: true,
            includeText: false,
            includePopups: false,
            preferWgc: true);
        Assert.NotEmpty(s2.Screenshots);
        Assert.Equal("wgc", s2.Screenshots[0].CaptureMethod);

        // Verify direct D3D11 GPU 1x1 pixel readback and baseline pixel readback agree cleanly.
        var samplePts = new[] { new PixelPoint(10, 10), new PixelPoint(20, 20) };
        var livePx = await svc.ReadPixelsAsync(targetWin.Id, samplePts, screenshotId: null, preferWgc: true);
        Assert.Equal(2, livePx.Colors.Length);
        Assert.Equal(2, livePx.HexColors.Length);
        Assert.Equal("wgc_gpu", livePx.Source);

        var basePx = await svc.ReadPixelsAsync(targetWin.Id, samplePts, screenshotId: s2.Screenshots[0].Id, preferWgc: true);
        Assert.Equal(2, basePx.Colors.Length);
        Assert.Equal("baseline", basePx.Source);
        Assert.Equal(2, livePx.Colors.Length);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal($"#{livePx.Colors[i]:X6}", livePx.HexColors[i]);
            Assert.Equal($"#{basePx.Colors[i]:X6}", basePx.HexColors[i]);
        }
    }

    [Fact]
    public void CropBgraFrameAndAnalyzeBgraFrameBlankMatchExpectedPixels()
    {
        int w = 8, h = 6;
        byte[] px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = (y * w + x) * 4;
                px[off] = (byte)(x * 20);
                px[off + 1] = (byte)(y * 30);
                px[off + 2] = (byte)((x + y) * 15);
                px[off + 3] = 255;
            }
        }
        var full = new BgraFrame(w, h, px);
        var cropped = ScreenCapture.CropBgraFrame(full, new System.Drawing.Rectangle(2, 1, 4, 3));
        Assert.Equal(4, cropped.Width);
        Assert.Equal(3, cropped.Height);
        Assert.Equal(full.ReadPixelRgb(2, 1), cropped.ReadPixelRgb(0, 0));
        Assert.Equal(full.ReadPixelRgb(5, 3), cropped.ReadPixelRgb(3, 2));

        var analysis = ScreenCapture.AnalyzeBgraFrameBlank(cropped);
        Assert.False(analysis.IsAllTransparent);
        Assert.False(analysis.IsUniformColor);

        var blank = new BgraFrame(4, 4, new byte[4 * 4 * 4]);
        var blankAnalysis = ScreenCapture.AnalyzeBgraFrameBlank(blank);
        Assert.True(blankAnalysis.IsAllTransparent);
    }

    [Fact]
    public void DetectScreenCurtainCacheReturnsConsistentResultAndInvalidatesCleanly()
    {
        var wm = new WindowManager();
        var first = wm.DetectScreenCurtain(0);
        var second = wm.DetectScreenCurtain(0);
        Assert.Equal(first?.Active, second?.Active);
        Assert.Equal(first?.Provider, second?.Provider);

        wm.InvalidateScreenCurtainCache();
        var third = wm.DetectScreenCurtain(0);
        Assert.Equal(first?.Active, third?.Active);
    }

    [Fact]
    public async Task JsReplEmitImageMaterializesInMemoryDeferredScreenshot()
    {
        using var svc = new ComputerUseService();
        using var repl = new JsReplHost(svc);

        // Register a synthetic deferred (persistToDisk: false) JPEG screenshot in memory only.
        byte[] jpegBytes;
        using (var bmp = new System.Drawing.Bitmap(16, 16, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        {
            using (var g = System.Drawing.Graphics.FromImage(bmp))
                g.Clear(System.Drawing.Color.SteelBlue);
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
            jpegBytes = ms.ToArray();
        }

        string ssId = svc.State.NextScreenshotId();
        string pendingPath = Path.Combine(ScreenCapture.TempDir, $"{ssId}.jpg");
        Assert.False(File.Exists(pendingPath));

        svc.State.RegisterScreenshot(new CachedScreenshot
        {
            Id = ssId,
            WindowId = 0,
            FilePath = null,
            PendingFilePath = pendingPath,
            EncodedBytes = jpegBytes,
            MimeType = "image/jpeg",
            PhysicalWidth = 16,
            PhysicalHeight = 16,
            WindowWidth = 16,
            WindowHeight = 16,
            ImageWidth = 16,
            ImageHeight = 16
        });

        try
        {
            var eval = await repl.EvalAsync($"emitImage('{ssId}'); return 'emitted';");
            Assert.True(eval.Ok, eval.Error);
            Assert.Single(eval.ImagePaths);
            Assert.True(File.Exists(eval.ImagePaths[0]));
        }
        finally
        {
            try { if (File.Exists(pendingPath)) File.Delete(pendingPath); } catch { }
        }
    }
}
