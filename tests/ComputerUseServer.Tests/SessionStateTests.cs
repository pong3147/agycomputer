using Xunit;

namespace ComputerUseServer.Tests;

public class SessionStateTests
{
    private static WindowObservation MakeObs(SessionState state, long windowId, string name = "Btn")
    {
        return new WindowObservation
        {
            ObservationId = state.NextObservationId(),
            WindowId = windowId,
            Elements = new Dictionary<int, CachedElement>
            {
                [0] = new CachedElement { Index = 0, Name = name }
            }
        };
    }

    [Fact]
    public void ObservationsAreEvictedBeyondMaxCap()
    {
        using var state = new SessionState();
        for (int i = 1; i <= SessionState.MaxCachedObservations + 10; i++)
        {
            state.SaveObservation(MakeObs(state, i, $"Win{i}"), Array.Empty<CachedScreenshot>());
        }

        Assert.Equal(SessionState.MaxCachedObservations, state.ObservationCount);
        Assert.Null(state.GetObservation(1));
        Assert.Null(state.GetObservation(10));
        Assert.NotNull(state.GetObservation(11));
        Assert.NotNull(state.GetObservation(SessionState.MaxCachedObservations + 10));
    }

    [Fact]
    public void ObservationCacheUsesTrueLruEvictionOnAccess()
    {
        using var state = new SessionState();
        for (int i = 1; i <= SessionState.MaxCachedObservations; i++)
        {
            state.SaveObservation(MakeObs(state, i, $"Win{i}"), Array.Empty<CachedScreenshot>());
        }

        // Touch window 1 via GetObservation and window 2 via GetElement so they move to MRU.
        Assert.NotNull(state.GetObservation(1));
        Assert.NotNull(state.GetElement(2, 0, out var elErr));
        Assert.Null(elErr);

        // Touch window 3 via TryAcquireElement lease so it also moves to MRU.
        using (var lease = state.TryAcquireElement(3, 0, out var leaseErr))
        {
            Assert.NotNull(lease);
            Assert.Null(leaseErr);
        }

        // Insert 2 new windows: windows 4 and 5 (the true LRU entries) must be evicted, while 1, 2, 3 remain!
        state.SaveObservation(MakeObs(state, 1001), Array.Empty<CachedScreenshot>());
        state.SaveObservation(MakeObs(state, 1002), Array.Empty<CachedScreenshot>());

        Assert.Equal(SessionState.MaxCachedObservations, state.ObservationCount);
        Assert.NotNull(state.GetObservation(1));
        Assert.NotNull(state.GetObservation(2));
        Assert.NotNull(state.GetObservation(3));
        Assert.Null(state.GetObservation(4));
        Assert.Null(state.GetObservation(5));
        Assert.NotNull(state.GetObservation(1001));
        Assert.NotNull(state.GetObservation(1002));
    }

    [Fact]
    public void ScreenshotsAreEvictedBeyondMaxCapWithTrueLruAndTempFileCleanup()
    {
        // Hold a ScreenCapture instance so ScreenCapture.TempDir stays alive throughout the test.
        using var capture = new ScreenCapture();
        using var state = new SessionState();
        string externalDir = Path.Combine(Path.GetTempPath(), $"agy_ss_ext_{Guid.NewGuid():N}");
        Directory.CreateDirectory(externalDir);

        string tempFileLru = Path.Combine(ScreenCapture.TempDir, $"ss_lru_{Guid.NewGuid():N}.png");
        string tempFileEvicted = Path.Combine(ScreenCapture.TempDir, $"ss_evict_{Guid.NewGuid():N}.png");
        string externalFile = Path.Combine(externalDir, "user_saved.png");

        try
        {
            File.WriteAllBytes(tempFileLru, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
            File.WriteAllBytes(tempFileEvicted, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
            File.WriteAllBytes(externalFile, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

            var ids = new List<string>();
            for (int i = 0; i < SessionState.MaxCachedScreenshots; i++)
            {
                string id = state.NextScreenshotId();
                ids.Add(id);
                string? filePath = i switch
                {
                    0 => tempFileLru,
                    1 => tempFileEvicted,
                    2 => externalFile,
                    _ => null
                };
                state.SaveDesktopScreenshot(new CachedScreenshot { Id = id, WindowId = 0, FilePath = filePath });
            }

            // Touch ids[0] so it moves to MRU and survives eviction.
            Assert.NotNull(state.GetScreenshot(ids[0]));

            // Push 2 more screenshots to evict ids[1] (inside TempDir) and ids[2] (external user file).
            state.SaveDesktopScreenshot(new CachedScreenshot { Id = state.NextScreenshotId(), WindowId = 0 });
            state.SaveDesktopScreenshot(new CachedScreenshot { Id = state.NextScreenshotId(), WindowId = 0 });

            Assert.Equal(SessionState.MaxCachedScreenshots, state.ScreenshotCount);
            Assert.NotNull(state.GetScreenshot(ids[0]));
            Assert.Null(state.GetScreenshot(ids[1]));
            Assert.Null(state.GetScreenshot(ids[2]));

            // TempDir file of evicted screenshot IS deleted; surviving MRU file and external user file are NOT deleted.
            Assert.True(File.Exists(tempFileLru));
            Assert.False(File.Exists(tempFileEvicted));
            Assert.True(File.Exists(externalFile));
        }
        finally
        {
            try { if (File.Exists(tempFileLru)) File.Delete(tempFileLru); } catch { }
            try { if (File.Exists(tempFileEvicted)) File.Delete(tempFileEvicted); } catch { }
            try { if (Directory.Exists(externalDir)) Directory.Delete(externalDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TryAcquireElementProvidesRefCountedLeaseAndClearMissingErrors()
    {
        using var state = new SessionState();

        // Missing window error
        Assert.Null(state.TryAcquireElement(999, 0, out string? missingWinErr));
        Assert.Contains("No cached accessibility state", missingWinErr ?? "", StringComparison.OrdinalIgnoreCase);

        var obs1 = MakeObs(state, 100, "SaveButton");
        state.SaveObservation(obs1, Array.Empty<CachedScreenshot>());

        // Missing element index error
        Assert.Null(state.TryAcquireElement(100, 42, out string? missingElErr));
        Assert.Contains("element_index 42 not found", missingElErr ?? "", StringComparison.OrdinalIgnoreCase);

        // Acquire two concurrent leases on the same observation
        var lease1 = state.TryAcquireElement(100, 0, out string? err1);
        var lease2 = state.TryAcquireElement(100, 0, out string? err2);
        Assert.NotNull(lease1);
        Assert.NotNull(lease2);
        Assert.Null(err1);
        Assert.Null(err2);
        Assert.Equal("SaveButton", lease1!.Element.Name);
        Assert.Same(obs1, lease1.Observation);

        // Replace observation for window 100 while leases are active
        var obs2 = MakeObs(state, 100, "NewSaveButton");
        state.SaveObservation(obs2, Array.Empty<CachedScreenshot>());

        // Existing lease still points cleanly to the original snapshot until disposed; double-dispose is safe.
        Assert.Equal("SaveButton", lease1.Element.Name);
        lease1.Dispose();
        lease1.Dispose();
        lease2!.Dispose();

        // Latest observation is now returned on new acquisition
        using var lease3 = state.TryAcquireElement(100, 0, out string? err3);
        Assert.NotNull(lease3);
        Assert.Null(err3);
        Assert.Equal("NewSaveButton", lease3!.Element.Name);
    }

    [Fact]
    public void PruneClosedWindowsRemovesOnlyDeadWindows()
    {
        using var state = new SessionState();
        state.SaveObservation(MakeObs(state, 200, "DeadWin"), Array.Empty<CachedScreenshot>());
        state.SaveObservation(MakeObs(state, 201, "AliveWin"), Array.Empty<CachedScreenshot>());
        state.SaveObservation(MakeObs(state, 202, "DeadWin2"), Array.Empty<CachedScreenshot>());

        int pruned = state.PruneClosedWindows(id => id == 201);
        Assert.Equal(2, pruned);
        Assert.Equal(1, state.ObservationCount);
        Assert.Null(state.GetObservation(200));
        Assert.NotNull(state.GetObservation(201));
        Assert.Null(state.GetObservation(202));
    }

    [Fact]
    public void DisposeClearsCachesDeletesOwnedTempScreenshotsAndRejectsSubsequentSaves()
    {
        using var capture = new ScreenCapture();
        var state = new SessionState();
        string externalDir = Path.Combine(Path.GetTempPath(), $"agy_disp_ext_{Guid.NewGuid():N}");
        Directory.CreateDirectory(externalDir);

        string ownedTempFile = Path.Combine(ScreenCapture.TempDir, $"ss_disp_{Guid.NewGuid():N}.png");
        string postDisposeTempFile = Path.Combine(ScreenCapture.TempDir, $"ss_after_{Guid.NewGuid():N}.png");
        string externalFile = Path.Combine(externalDir, "keep_me.png");

        try
        {
            File.WriteAllBytes(ownedTempFile, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
            File.WriteAllBytes(postDisposeTempFile, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
            File.WriteAllBytes(externalFile, new byte[] { 0x89, 0x50, 0x4E, 0x47 });

            var ssOwned = new CachedScreenshot { Id = state.NextScreenshotId(), WindowId = 1, FilePath = ownedTempFile };
            var ssExternal = new CachedScreenshot { Id = state.NextScreenshotId(), WindowId = 1, FilePath = externalFile };
            state.SaveObservation(MakeObs(state, 1, "Win1"), new[] { ssOwned, ssExternal });

            Assert.Equal(1, state.ObservationCount);
            Assert.Equal(2, state.ScreenshotCount);

            state.Dispose();
            state.Dispose(); // Idempotent

            Assert.Equal(0, state.ObservationCount);
            Assert.Equal(0, state.ScreenshotCount);
            Assert.False(File.Exists(ownedTempFile));
            Assert.True(File.Exists(externalFile));

            // Subsequent saves after Dispose do not retain entries and clean up temp files immediately.
            state.RegisterScreenshot(new CachedScreenshot { Id = state.NextScreenshotId(), WindowId = 2, FilePath = postDisposeTempFile });
            Assert.Equal(0, state.ScreenshotCount);
            Assert.False(File.Exists(postDisposeTempFile));
        }
        finally
        {
            try { if (File.Exists(ownedTempFile)) File.Delete(ownedTempFile); } catch { }
            try { if (File.Exists(postDisposeTempFile)) File.Delete(postDisposeTempFile); } catch { }
            try { if (Directory.Exists(externalDir)) Directory.Delete(externalDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SaveObservationWithPreserveExistingElementsKeepsUiaCacheAndOriginalElementTtl()
    {
        using var state = new SessionState();
        var originalCapturedAt = DateTime.UtcNow.AddSeconds(-25);
        var initialObs = MakeObs(state, 555, "SubmitButton");
        initialObs.CapturedAtUtc = originalCapturedAt;
        initialObs.ElementsCapturedAtUtc = originalCapturedAt;
        initialObs.Elements[0].CapturedAtUtc = originalCapturedAt;

        state.SaveObservation(initialObs, Array.Empty<CachedScreenshot>());

        // Simulate refresh: "screenshot" (includeText: false) with empty Elements
        var shotOnlyObs = new WindowObservation
        {
            ObservationId = state.NextObservationId(),
            WindowId = 555,
            Elements = new Dictionary<int, CachedElement>(),
            ScreenshotIds = new List<string> { "ss_new_only" },
            CapturedAtUtc = DateTime.UtcNow
        };
        state.SaveObservation(shotOnlyObs, Array.Empty<CachedScreenshot>(), preserveExistingElements: true);

        var el = state.GetElement(555, 0, out string? err);
        Assert.Null(err);
        Assert.NotNull(el);
        Assert.Equal("SubmitButton", el!.Name);
        Assert.Equal(originalCapturedAt, el.CapturedAtUtc);
    }

    [Fact]
    public void ParseRefreshModeRejectsTyposAndAcceptsValidModes()
    {
        Assert.Equal((false, false, false), ComputerUseService.ParseRefreshMode("none"));
        Assert.Equal((true, false, true), ComputerUseService.ParseRefreshMode("screenshot"));
        Assert.Equal((false, true, true), ComputerUseService.ParseRefreshMode("text"));
        Assert.Equal((true, true, true), ComputerUseService.ParseRefreshMode("both"));
        Assert.Throws<ArgumentException>(() => ComputerUseService.ParseRefreshMode("screensht"));
    }

    [Fact]
    public async Task ExecuteSequenceRejectsScrollStepWithoutCoordinates()
    {
        using var svc = new ComputerUseService();
        var steps = System.Text.Json.Nodes.JsonNode.Parse("""[{"type":"scroll","direction":"down"}]""")!.AsArray();
        var ex = await Assert.ThrowsAsync<SequenceExecutionException>(() =>
            svc.ExecuteSequenceAsync(windowId: null, steps: steps, refresh: "none"));
        Assert.Contains("requires both 'x' and 'y'", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
