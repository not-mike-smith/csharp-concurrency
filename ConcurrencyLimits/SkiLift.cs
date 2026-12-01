namespace ConcurrencyLimits;

/// <summary>
/// The per-endpoint rate limiter from the refactor that failed integration testing, reproduced faithfully.
/// Each endpoint has a lift with as many chairs as its
/// rate limit allows per <c>period</c> (a <see cref="SemaphoreSlim"/>). A request boards a chair, rides for one
/// period, gets off (freeing the chair), and only then is its call started.
/// <para>
/// Because every chair is held for a full period, an endpoint never gets more than its limit in any period.
/// But every call is delayed by at least one period even when nothing else is running, nothing tracks how
/// many calls are still in flight once they've left the lift, and requests can't be cancelled: a request
/// that's waiting for a chair is always sent, even if its element has already failed.
/// </para>
/// Endpoints without a rate limit skip the lift.
/// </summary>
public sealed class SkiLift(TimeSpan period) : IRateLimiter
{
    // ApplyRateLimit is never called concurrently, so a plain Dictionary is safe.
    private readonly Dictionary<EndpointProfile, SemaphoreSlim> _lifts = new();

    public RateLimitingResult<TResult> ApplyRateLimit<TResult>(
        EndpointProfile endpoint,
        Func<CancellationToken, Task<TResult>> taskFactory,
        CancellationToken cancellationToken)
    {
        // Like the real one, it ignores the cancellation token, both while waiting and for the call itself.
        var task = endpoint.RateLimitPerSecond > 0
            ? RideAsync(LiftFor(endpoint), taskFactory)
            : taskFactory(CancellationToken.None);

        return new RateLimitingResult<TResult> { Task = task, Temperature = SystemTemperature.Cool };
    }

    private SemaphoreSlim LiftFor(EndpointProfile endpoint)
    {
        if (!_lifts.TryGetValue(endpoint, out var lift))
        {
            var chairs = Math.Max(1, (int)(endpoint.RateLimitPerSecond * period.TotalSeconds));
            _lifts[endpoint] = lift = new SemaphoreSlim(chairs, chairs);
        }
        return lift;
    }

    private async Task<TResult> RideAsync<TResult>(SemaphoreSlim lift, Func<CancellationToken, Task<TResult>> taskFactory)
    {
        await lift.WaitAsync();
        try
        {
            await Task.Delay(period);
        }
        finally
        {
            // The chair is free as soon as the ride ends, before the call starts.
            lift.Release();
        }

        return await taskFactory(CancellationToken.None);
    }

    public override string ToString() => $"SkiLift(period={period.TotalMilliseconds}ms)";
}
