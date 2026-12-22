namespace Bfs.Seed.Storage.Internal;

/// <summary>Creation times that grow with every call, even if the clock stands still or goes back (N-2).</summary>
internal sealed class CreationClock(TimeProvider time)
{
    private readonly Lock gate = new();
    private long last;

    public DateTimeOffset Next()
    {
        lock (gate)
        {
            last = Math.Max(time.GetUtcNow().UtcTicks, last + 1);
            return new DateTimeOffset(last, TimeSpan.Zero);
        }
    }
}
