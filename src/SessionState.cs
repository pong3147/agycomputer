using System.Runtime.InteropServices;

namespace ComputerUseServer;

public sealed class SessionState : IDisposable
{
    private sealed class ObservationEntry
    {
        public WindowObservation Observation { get; }
        public LinkedListNode<long> OrderNode { get; }
        public int ActiveLeases;
        public bool Evicted;
        public bool ComReleased;

        public ObservationEntry(WindowObservation observation, LinkedListNode<long> orderNode)
        {
            Observation = observation;
            OrderNode = orderNode;
        }
    }

    private sealed class ScreenshotEntry
    {
        public CachedScreenshot Screenshot { get; }
        public LinkedListNode<string> OrderNode { get; }

        public ScreenshotEntry(CachedScreenshot screenshot, LinkedListNode<string> orderNode)
        {
            Screenshot = screenshot;
            OrderNode = orderNode;
        }
    }

    /// <summary>
    /// Ref-counted lease that guarantees the underlying UIA COM RCWs for a CachedElement's
    /// WindowObservation will not be released while the caller is actively using them.
    /// </summary>
    public sealed class ElementLease : IDisposable
    {
        private Action? _onDispose;

        public CachedElement Element { get; }
        public WindowObservation Observation { get; }

        internal ElementLease(WindowObservation observation, CachedElement element, Action onDispose)
        {
            Observation = observation;
            Element = element;
            _onDispose = onDispose;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _onDispose, null)?.Invoke();
        }
    }

    private readonly object _lock = new();
    private readonly Dictionary<long, ObservationEntry> _windowObservations = new();
    private readonly LinkedList<long> _observationOrder = new();
    private readonly Dictionary<string, ScreenshotEntry> _screenshots = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _screenshotOrder = new();
    internal const int MaxCachedObservations = 30;
    internal const int MaxCachedScreenshots = 60;
    internal const int MaxRetainedBaselineFrames = 8;
    private long _seq;
    private bool _disposed;

    internal int ObservationCount
    {
        get { lock (_lock) return _windowObservations.Count; }
    }

    internal int ScreenshotCount
    {
        get { lock (_lock) return _screenshots.Count; }
    }

    public string NextObservationId() => $"obs_{Interlocked.Increment(ref _seq)}";
    public string NextScreenshotId() => $"ss_{Interlocked.Increment(ref _seq)}";

    public void SaveObservation(WindowObservation obs, IEnumerable<CachedScreenshot> screenshots, bool preserveExistingElements = false)
    {
        var comToRelease = new List<object>();
        var filesToDelete = new List<string>();

        lock (_lock)
        {
            if (_disposed)
            {
                DetachObservationComLocked(obs, comToRelease);
                if (screenshots != null)
                {
                    foreach (var ss in screenshots)
                        CollectTempFileForDelete(ss, filesToDelete);
                }
            }
            else
            {
                if (preserveExistingElements &&
                    obs.Elements.Count == 0 &&
                    _windowObservations.TryGetValue(obs.WindowId, out var existingEntry) &&
                    existingEntry.Observation.Elements.Count > 0 &&
                    existingEntry.Observation.Pid == obs.Pid &&
                    string.Equals(existingEntry.Observation.ClassName, obs.ClassName, StringComparison.OrdinalIgnoreCase))
                {
                    // Preserve existing UIA elements, their original CapturedAtUtc TTLs, and any active ElementLeases.
                    existingEntry.Observation.ScreenshotIds = new List<string>(obs.ScreenshotIds);
                    existingEntry.Observation.WindowOriginX = obs.WindowOriginX;
                    existingEntry.Observation.WindowOriginY = obs.WindowOriginY;
                    existingEntry.Observation.CapturedAtUtc = obs.CapturedAtUtc;
                    TouchObservationLocked(existingEntry);
                }
                else
                {
                    if (_windowObservations.TryGetValue(obs.WindowId, out var oldEntry))
                    {
                        _observationOrder.Remove(oldEntry.OrderNode);
                        _windowObservations.Remove(obs.WindowId);
                        MarkEvictedLocked(oldEntry, comToRelease);
                    }

                    var node = _observationOrder.AddLast(obs.WindowId);
                    _windowObservations[obs.WindowId] = new ObservationEntry(obs, node);

                    while (_observationOrder.Count > MaxCachedObservations && _observationOrder.First != null)
                    {
                        long oldestWinId = _observationOrder.First.Value;
                        _observationOrder.RemoveFirst();
                        if (_windowObservations.Remove(oldestWinId, out var evicted))
                        {
                            MarkEvictedLocked(evicted, comToRelease);
                        }
                    }
                }

                if (screenshots != null)
                {
                    foreach (var ss in screenshots)
                    {
                        AddScreenshotLocked(ss, filesToDelete);
                    }
                }
            }
        }

        ReleaseComObjects(comToRelease);
        DeleteTempFiles(filesToDelete);
    }

    public void SaveDesktopScreenshot(CachedScreenshot ss) => RegisterScreenshot(ss);

    public void RegisterScreenshot(CachedScreenshot ss)
    {
        var filesToDelete = new List<string>();
        lock (_lock)
        {
            if (_disposed)
            {
                CollectTempFileForDelete(ss, filesToDelete);
            }
            else
            {
                AddScreenshotLocked(ss, filesToDelete);
            }
        }
        DeleteTempFiles(filesToDelete);
    }

    public WindowObservation? GetObservation(long windowId)
    {
        lock (_lock)
        {
            if (!_windowObservations.TryGetValue(windowId, out var entry))
                return null;

            TouchObservationLocked(entry);
            return entry.Observation;
        }
    }

    public CachedScreenshot? GetScreenshot(string screenshotId)
    {
        if (string.IsNullOrWhiteSpace(screenshotId))
            return null;

        lock (_lock)
        {
            if (!_screenshots.TryGetValue(screenshotId, out var entry))
                return null;

            TouchScreenshotLocked(entry);
            return entry.Screenshot;
        }
    }

    public CachedElement? GetElement(long windowId, int elementIndex, out string? error)
    {
        lock (_lock)
        {
            if (!_windowObservations.TryGetValue(windowId, out var entry))
            {
                error = $"No cached accessibility state for window {windowId}. Call computer_get_window_state with include_text=true first.";
                return null;
            }

            TouchObservationLocked(entry);

            if (!entry.Observation.Elements.TryGetValue(elementIndex, out var el))
            {
                error = $"element_index {elementIndex} not found in latest observation ({entry.Observation.ObservationId}, {entry.Observation.Elements.Count} elements) for window {windowId}. Re-observe with computer_get_window_state.";
                return null;
            }

            error = null;
            return el;
        }
    }

    public ElementLease? TryAcquireElement(long windowId, int elementIndex, out string? error)
    {
        lock (_lock)
        {
            if (!_windowObservations.TryGetValue(windowId, out var entry))
            {
                error = $"No cached accessibility state for window {windowId}. Call computer_get_window_state with include_text=true first.";
                return null;
            }

            TouchObservationLocked(entry);

            if (!entry.Observation.Elements.TryGetValue(elementIndex, out var el))
            {
                error = $"element_index {elementIndex} not found in latest observation ({entry.Observation.ObservationId}, {entry.Observation.Elements.Count} elements) for window {windowId}. Re-observe with computer_get_window_state.";
                return null;
            }

            entry.ActiveLeases++;
            error = null;
            return new ElementLease(entry.Observation, el, () => ReleaseLease(entry));
        }
    }

    public int? TryFindCachedElementIndexByRuntimeId(long windowId, int pid, string className, int[]? runtimeId)
    {
        if (runtimeId == null || runtimeId.Length == 0)
            return null;

        lock (_lock)
        {
            if (!_windowObservations.TryGetValue(windowId, out var entry))
                return null;
            var obs = entry.Observation;
            if (obs.Pid != pid || !string.Equals(obs.ClassName, className, StringComparison.OrdinalIgnoreCase))
                return null;

            foreach (var kv in obs.Elements)
            {
                var cachedRid = kv.Value.RuntimeId;
                if (cachedRid != null && cachedRid.Length == runtimeId.Length && cachedRid.AsSpan().SequenceEqual(runtimeId))
                    return kv.Key;
            }
            return null;
        }
    }

    /// <summary>
    /// Evicts cached observations whose windows are no longer alive and releases their UIA COM RCWs.
    /// </summary>
    public int PruneClosedWindows(Func<long, bool>? isWindowAlive = null)
    {
        var predicate = isWindowAlive ?? (id => NativeMethods.IsWindow(new IntPtr(id)));
        List<long> candidateIds;
        lock (_lock)
        {
            if (_windowObservations.Count == 0)
                return 0;
            candidateIds = _windowObservations.Keys.ToList();
        }

        var deadIds = new List<long>();
        foreach (long winId in candidateIds)
        {
            bool alive;
            try { alive = predicate(winId); }
            catch { alive = true; }
            if (!alive)
                deadIds.Add(winId);
        }

        if (deadIds.Count == 0)
            return 0;

        var comToRelease = new List<object>();
        int pruned = 0;
        lock (_lock)
        {
            foreach (long winId in deadIds)
            {
                if (_windowObservations.Remove(winId, out var entry))
                {
                    _observationOrder.Remove(entry.OrderNode);
                    MarkEvictedLocked(entry, comToRelease);
                    pruned++;
                }
            }
        }

        ReleaseComObjects(comToRelease);
        return pruned;
    }

    public static void ReleaseObservationComObjects(WindowObservation? obs)
    {
        if (obs == null) return;
        var comToRelease = new List<object>();
        DetachObservationComLocked(obs, comToRelease);
        ReleaseComObjects(comToRelease);
    }

    private void ReleaseLease(ObservationEntry entry)
    {
        List<object>? comToRelease = null;
        lock (_lock)
        {
            if (entry.ActiveLeases > 0)
                entry.ActiveLeases--;

            if (entry.ActiveLeases == 0 && entry.Evicted && !entry.ComReleased)
            {
                entry.ComReleased = true;
                comToRelease = new List<object>();
                DetachObservationComLocked(entry.Observation, comToRelease);
            }
        }

        if (comToRelease != null)
            ReleaseComObjects(comToRelease);
    }

    private void TouchObservationLocked(ObservationEntry entry)
    {
        if (entry.OrderNode.List == _observationOrder && !ReferenceEquals(_observationOrder.Last, entry.OrderNode))
        {
            _observationOrder.Remove(entry.OrderNode);
            _observationOrder.AddLast(entry.OrderNode);
        }
    }

    private void TouchScreenshotLocked(ScreenshotEntry entry)
    {
        if (entry.OrderNode.List == _screenshotOrder && !ReferenceEquals(_screenshotOrder.Last, entry.OrderNode))
        {
            _screenshotOrder.Remove(entry.OrderNode);
            _screenshotOrder.AddLast(entry.OrderNode);
        }
    }

    private void AddScreenshotLocked(CachedScreenshot ss, List<string> filesToDelete)
    {
        if (_screenshots.TryGetValue(ss.Id, out var existing))
        {
            _screenshotOrder.Remove(existing.OrderNode);
            _screenshots.Remove(ss.Id);
            if (!string.Equals(existing.Screenshot.FilePath, ss.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                CollectTempFileForDelete(existing.Screenshot, filesToDelete);
            }
        }

        var node = _screenshotOrder.AddLast(ss.Id);
        _screenshots[ss.Id] = new ScreenshotEntry(ss, node);

        while (_screenshotOrder.Count > MaxCachedScreenshots && _screenshotOrder.First != null)
        {
            string oldestId = _screenshotOrder.First.Value;
            _screenshotOrder.RemoveFirst();
            if (_screenshots.Remove(oldestId, out var evicted))
            {
                evicted.Screenshot.BaselineFrame = null;
                CollectTempFileForDelete(evicted.Screenshot, filesToDelete);
            }
        }

        // Bound in-memory uncompressed BGRA baseline frames to avoid unbounded RAM growth.
        int retainedBaselines = 0;
        for (var cur = _screenshotOrder.Last; cur != null; cur = cur.Previous)
        {
            if (_screenshots.TryGetValue(cur.Value, out var entry) && entry.Screenshot.BaselineFrame != null)
            {
                retainedBaselines++;
                if (retainedBaselines > MaxRetainedBaselineFrames)
                {
                    entry.Screenshot.BaselineFrame = null;
                }
            }
        }
    }

    private static void MarkEvictedLocked(ObservationEntry entry, List<object> comToRelease)
    {
        entry.Evicted = true;
        if (entry.ActiveLeases == 0 && !entry.ComReleased)
        {
            entry.ComReleased = true;
            DetachObservationComLocked(entry.Observation, comToRelease);
        }
    }

    private static void DetachObservationComLocked(WindowObservation obs, List<object> comToRelease)
    {
        foreach (var cached in obs.Elements.Values)
        {
            var el = cached.Element;
            cached.Element = null;
            if (el != null)
                comToRelease.Add(el);
        }
    }

    private static void ReleaseComObjects(List<object> comObjects)
    {
        foreach (var el in comObjects)
        {
            try
            {
                if (Marshal.IsComObject(el))
                    Marshal.ReleaseComObject(el);
            }
            catch { }
        }
    }

    private static void CollectTempFileForDelete(CachedScreenshot ss, List<string> filesToDelete)
    {
        string? filePath = ss.FilePath;
        if (!string.IsNullOrWhiteSpace(filePath) && ScreenCapture.IsPathInsideTempDir(filePath))
        {
            filesToDelete.Add(filePath);
        }
    }

    private static void DeleteTempFiles(List<string> filePaths)
    {
        foreach (var path in filePaths)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        var comToRelease = new List<object>();
        var filesToDelete = new List<string>();

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var entry in _windowObservations.Values)
            {
                MarkEvictedLocked(entry, comToRelease);
            }
            _windowObservations.Clear();
            _observationOrder.Clear();

            foreach (var ssEntry in _screenshots.Values)
            {
                ssEntry.Screenshot.BaselineFrame = null;
                CollectTempFileForDelete(ssEntry.Screenshot, filesToDelete);
            }
            _screenshots.Clear();
            _screenshotOrder.Clear();
        }

        ReleaseComObjects(comToRelease);
        DeleteTempFiles(filesToDelete);
    }
}
