namespace ConcurrencyLimits;

/// <summary>The fake APIs' normal response times.</summary>
public static class LatencyCurve
{
    public static readonly TimeSpan DefaultMin = TimeSpan.FromMilliseconds(10);
    public static readonly TimeSpan DefaultMax = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A random response time from 10 ms to 30 s, drawn so that short calls are far more common than long ones:
    /// half take under about 0.5 s, but there is a long tail.
    /// </summary>
    public static TimeSpan Next() => Next(DefaultMin, DefaultMax);

    /// <summary>
    /// A random response time from <paramref name="min"/> to <paramref name="max"/>, spread evenly on a log scale
    /// (the same shape as <see cref="Next()"/>): each doubling of the response time is equally likely.
    /// </summary>
    public static TimeSpan Next(TimeSpan min, TimeSpan max)
    {
        // Random.Shared is a static, thread-safe instance; there's nothing to construct.
        // NextDouble() only returns [0, 1), so scale it into [minValue, maxValue) ourselves.
        var minValue = Math.Log(min.TotalMilliseconds);
        var maxValue = Math.Log(max.TotalMilliseconds);
        var waitTimeLn = minValue + Random.Shared.NextDouble() * (maxValue - minValue);
        return TimeSpan.FromMilliseconds((int)Math.Exp(waitTimeLn));
    }
}
