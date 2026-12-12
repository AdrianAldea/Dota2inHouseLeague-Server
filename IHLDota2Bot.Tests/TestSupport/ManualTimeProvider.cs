namespace IHLDota2Bot.Tests.TestSupport;

/// <summary>
/// A <see cref="TimeProvider"/> whose clock only moves when the test advances it,
/// so lobby timeouts can be exercised deterministically by calling the sweep directly.
/// </summary>
internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset now = start;

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan by) => now += by;
}
