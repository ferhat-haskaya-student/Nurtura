using Nurtura.Core;

namespace Nurtura.Tests.Infrastructure;

// The app's TimeProvider in the tests. It gives the real time until a test sets its own; every test starts
// from the real time again (IntegrationTest resets it).
public sealed class TestClock : TimeProvider
{
    private readonly Lock _lock = new();
    private DateTimeOffset? _utcNow;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _utcNow ?? base.GetUtcNow();
        }
    }

    // Stops the clock at this Poland date and time.
    public void SetPoland(DateOnly date, TimeOnly time)
    {
        if (!PolandTime.TryToUtc(date, time, out var utc))
        {
            throw new ArgumentException($"{date} {time} does not exist in Poland time.");
        }

        lock (_lock)
        {
            _utcNow = new DateTimeOffset(utc, TimeSpan.Zero);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _utcNow = null;
        }
    }
}
