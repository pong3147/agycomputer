using System.Runtime.InteropServices;

namespace ComputerUseServer;

public sealed class SessionState
{
    private readonly object _lock = new();
    private readonly Dictionary<long, WindowObservation> _windowObservations = new();
    private readonly LinkedList<long> _observationOrder = new();
    private readonly Dictionary<string, CachedScreenshot> _screenshots = new();
    private readonly Queue<string> _screenshotOrder = new();
    internal const int MaxCachedObservations = 30;
    internal const int MaxCachedScreenshots = 60;
    private long _seq;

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

    public void SaveObservation(WindowObservation obs, IEnumerable<CachedScreenshot> screenshots)
    {
        var toRelease = new List<WindowObservation>();
        lock (_lock)
        {
            if (_windowObservations.TryGetValue(obs.WindowId, out var oldObs))
            {
                toRelease.Add(oldObs);
                _observationOrder.Remove(obs.WindowId);
            }

            _windowObservations[obs.WindowId] = obs;
            _observationOrder.AddLast(obs.WindowId);

            while (_observationOrder.Count > MaxCachedObservations && _observationOrder.First != null)
            {
                long oldestWinId = _observationOrder.First.Value;
                _observationOrder.RemoveFirst();
                if (_windowObservations.Remove(oldestWinId, out var evicted))
                    toRelease.Add(evicted);
            }

            foreach (var ss in screenshots)
            {
                _screenshots[ss.Id] = ss;
                _screenshotOrder.Enqueue(ss.Id);
                while (_screenshotOrder.Count > MaxCachedScreenshots)
                {
                    var oldest = _screenshotOrder.Dequeue();
                    _screenshots.Remove(oldest);
                }
            }
        }

        foreach (var old in toRelease)
            ReleaseObservationComObjects(old);
    }

    private static void ReleaseObservationComObjects(WindowObservation obs)
    {
        foreach (var cached in obs.Elements.Values)
        {
            var el = cached.Element;
            cached.Element = null;
            if (el != null)
            {
                try
                {
                    if (Marshal.IsComObject(el))
                        Marshal.ReleaseComObject(el);
                }
                catch { }
            }
        }
    }

    public void SaveDesktopScreenshot(CachedScreenshot ss)
    {
        lock (_lock)
        {
            _screenshots[ss.Id] = ss;
            _screenshotOrder.Enqueue(ss.Id);
            while (_screenshotOrder.Count > MaxCachedScreenshots)
            {
                var oldest = _screenshotOrder.Dequeue();
                _screenshots.Remove(oldest);
            }
        }
    }

    public WindowObservation? GetObservation(long windowId)
    {
        lock (_lock)
        {
            return _windowObservations.TryGetValue(windowId, out var obs) ? obs : null;
        }
    }

    public CachedScreenshot? GetScreenshot(string screenshotId)
    {
        lock (_lock)
        {
            return _screenshots.TryGetValue(screenshotId, out var ss) ? ss : null;
        }
    }

    public CachedElement? GetElement(long windowId, int elementIndex, out string? error)
    {
        lock (_lock)
        {
            if (!_windowObservations.TryGetValue(windowId, out var obs))
            {
                error = $"No cached accessibility state for window {windowId}. Call computer_get_window_state with include_text=true first.";
                return null;
            }
            if (!obs.Elements.TryGetValue(elementIndex, out var el))
            {
                error = $"element_index {elementIndex} not found in latest observation ({obs.ObservationId}, {obs.Elements.Count} elements) for window {windowId}. Re-observe with computer_get_window_state.";
                return null;
            }
            error = null;
            return el;
        }
    }
}
