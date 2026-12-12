namespace IHLDota2Bot.Tests.TestSupport;

/// <summary>A <see cref="TimeProvider"/> frozen at a given instant, advanced by hand.</summary>
internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset now = now;

    public override DateTimeOffset GetUtcNow() => now;

    public void Advance(TimeSpan by) => now += by;
}
