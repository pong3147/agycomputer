using Xunit;

namespace ComputerUseServer.Tests;

public class SessionStateTests
{
    [Fact]
    public void ObservationsAreEvictedBeyondMaxCap()
    {
        var state = new SessionState();
        for (int i = 1; i <= SessionState.MaxCachedObservations + 10; i++)
        {
            var obs = new WindowObservation
            {
                ObservationId = state.NextObservationId(),
                WindowId = i,
                Elements = new Dictionary<int, CachedElement>
                {
                    [0] = new CachedElement { Index = 0, Name = $"Win{i}" }
                }
            };
            state.SaveObservation(obs, Array.Empty<CachedScreenshot>());
        }

        Assert.Equal(SessionState.MaxCachedObservations, state.ObservationCount);
        Assert.Null(state.GetObservation(1));
        Assert.Null(state.GetObservation(10));
        Assert.NotNull(state.GetObservation(11));
        Assert.NotNull(state.GetObservation(SessionState.MaxCachedObservations + 10));
    }

    [Fact]
    public void ScreenshotsAreEvictedBeyondMaxCap()
    {
        var state = new SessionState();
        var ids = new List<string>();
        for (int i = 1; i <= SessionState.MaxCachedScreenshots + 15; i++)
        {
            string id = state.NextScreenshotId();
            ids.Add(id);
            state.SaveDesktopScreenshot(new CachedScreenshot { Id = id, WindowId = 0 });
        }

        Assert.Equal(SessionState.MaxCachedScreenshots, state.ScreenshotCount);
        Assert.Null(state.GetScreenshot(ids[0]));
        Assert.Null(state.GetScreenshot(ids[14]));
        Assert.NotNull(state.GetScreenshot(ids[15]));
        Assert.NotNull(state.GetScreenshot(ids[^1]));
    }
}
