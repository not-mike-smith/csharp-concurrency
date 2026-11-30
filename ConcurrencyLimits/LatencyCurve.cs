namespace ConcurrencyLimits;

/// <summary>The fake APIs' normal response times.</summary>
public static class LatencyCurve
{
    /// <summary>
    /// A random response time from 10 ms to 30 s, drawn so that short calls are far more common than long ones:
    /// half take under about 0.5 s, but there is a long tail.
    /// </summary>
    public static TimeSpan Next()
    {
        // Random.Shared is a static, thread-safe instance; there's nothing to construct.
        // NextDouble() only returns [0, 1), so scale it into [minValue, maxValue) ourselves.
        var minValue = Math.Log(10d);
        var maxValue = Math.Log(30_000d);
        var waitTimeLn = minValue + Random.Shared.NextDouble() * (maxValue - minValue);
        var waitTimeInMs = Math.Exp(waitTimeLn);
        return TimeSpan.FromMilliseconds((int)waitTimeInMs);
    }
}
