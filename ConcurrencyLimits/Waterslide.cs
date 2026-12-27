namespace ConcurrencyLimits;

/// <summary>How many seats (calls in flight) each endpoint gets, for the limiters that are configured per endpoint.</summary>
public enum SeatRule
{
    /// <summary>As many seats as the endpoint's rate limit per second.</summary>
    Rate,

    /// <summary>The rate limit times the endpoint's calls per element, so busier endpoints get more seats.</summary>
    Scaled,
}

public static class SeatRules
{
    public static readonly IReadOnlyDictionary<string, SeatRule> ByName =
        new Dictionary<string, SeatRule>(StringComparer.OrdinalIgnoreCase)
        {
            ["rate"] = SeatRule.Rate,
            ["scaled"] = SeatRule.Scaled,
        };

    public static int SeatsFor(this SeatRule rule, EndpointProfile endpoint) => Math.Max(1, rule switch
    {
        SeatRule.Rate => endpoint.RateLimitPerSecond,
        _ => endpoint.RateLimitPerSecond * endpoint.CallsPerElement,
    });

    public static string Describe(this SeatRule rule) => rule == SeatRule.Rate ? "rate" : "rate x calls";
}

/// <summary>
/// The team's next step after <see cref="SkiLift"/>: the same lift, except that a seat isn't freed until the call it
/// started has finished. A request takes one of the endpoint's seats, waits <c>wait</c> (1 s, or none), sends its
/// call, and gives the seat back when the response arrives or the call times out.
/// <para>
/// Calls in flight therefore never exceed the endpoint's seats, and with the 1 s wait and as many seats as the
/// rate limit, the endpoint never gets more than its limit in any second. But one number now sets both: each
/// seat starts at most one call per (wait + response time), so a slow vendor slows it down, and more seats mean
/// a higher possible rate. Like the ski-lift, it ignores cancellation: queued requests are always sent.
/// </para>
/// Endpoints without a rate limit skip the slide.
/// </summary>
public sealed class Waterslide(TimeSpan wait, SeatRule seats) : IRateLimiter
{
    // ApplyRateLimit is never called concurrently, so a plain Dictionary is safe.
    private readonly Dictionary<EndpointProfile, SemaphoreSlim> _slides = new();

    public RateLimitingResult<TResult> ApplyRateLimit<TResult>(
        EndpointProfile endpoint,
        Func<CancellationToken, Task<TResult>> taskFactory,
        CancellationToken cancellationToken)
    {
        var task = endpoint.RateLimitPerSecond > 0
            ? SlideAsync(SlideFor(endpoint), taskFactory)
            : taskFactory(CancellationToken.None);

        return new RateLimitingResult<TResult> { Task = task, Temperature = SystemTemperature.Cool };
    }

    /// <summary>The seats each endpoint gets, for the run summary.</summary>
    public int SeatsFor(EndpointProfile endpoint) => seats.SeatsFor(endpoint);

    private SemaphoreSlim SlideFor(EndpointProfile endpoint)
    {
        if (!_slides.TryGetValue(endpoint, out var slide))
        {
            var count = seats.SeatsFor(endpoint);
            _slides[endpoint] = slide = new SemaphoreSlim(count, count);
        }
        return slide;
    }

    private async Task<TResult> SlideAsync<TResult>(SemaphoreSlim slide, Func<CancellationToken, Task<TResult>> taskFactory)
    {
        await slide.WaitAsync();
        try
        {
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }
            return await taskFactory(CancellationToken.None);
        }
        finally
        {
            // The seat is free only once the call has finished: the change from the ski-lift.
            slide.Release();
        }
    }

    public override string ToString() => $"Waterslide(wait={wait.TotalMilliseconds}ms, seats={seats.Describe()})";
}
