using Evariops.Kubernetes.Testing;

namespace Evariops.Kubernetes.Tests.Operators;

/// <summary>
/// A manual clock whose wall time can step on its own, as NTP or a resumed virtual machine moves it, while its
/// monotonic time and its timers go on.
/// </summary>
internal sealed class SteppedClock(ManualTimeProvider inner) : TimeProvider
{
    private TimeSpan _offset;

    public void StepWall(TimeSpan step) => _offset += step;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + _offset;

    public override long GetTimestamp() => inner.GetTimestamp();

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => inner.CreateTimer(callback, state, dueTime, period);
}
