using System.Threading.RateLimiting;

namespace ConcurrencyLimits;

/// <summary>
/// The proposed replacement for <see cref="SkiLift"/>: a cap on calls in flight across all endpoints, plus a
/// token bucket per endpoint, both from <c>System.Threading.RateLimiting</c>. Every call goes through, in order:
/// <list type="number">
/// <item>Optionally, a <b>bulkhead</b>: a <see cref="ConcurrencyLimiter"/> per endpoint, so one struggling
///   endpoint can't hold every in-flight slot and stall calls to the others. Each endpoint's share of
///   <c>maxInFlight</c> is proportional to its rate limit.</item>
/// <item>The <b>in-flight cap</b>: one <see cref="ConcurrencyLimiter"/> with <c>maxInFlight</c> permits, held until
///   the call finishes. Set below the free file descriptors, it keeps the process from running out however slow
///   the vendor gets.</item>
/// <item>The endpoint's <b>token bucket</b>, configured as in <see cref="TokenBucketLimiter"/>.</item>
/// </list>
/// The in-flight slot is taken before the token on purpose. Taking the token first would let requests hold tokens
/// while waiting for a slot and then all go out together when slots free up, bursting past the vendor's limit.
/// <para>
/// Every wait honours the request's cancellation token, so a request whose element has failed leaves the queue
/// without being sent, and the token is passed on to the call so it can be abandoned in flight too.
/// Reports Warm when requests are queued for an in-flight slot or fewer than 20% of the slots are free.
/// </para>
/// <see cref="PerEndpointCaps"/> builds a variant with no in-flight cap across endpoints: just a
/// <see cref="ConcurrencyLimiter"/> per endpoint, sized by a <see cref="SeatRule"/>, and the token buckets. Calls in
/// flight are then bounded only by the sum of the endpoints' caps.
/// </summary>
public sealed class GuardedLimiter : IRateLimiter
{
    private readonly int? _maxInFlight;
    private readonly Func<EndpointProfile, int>? _bulkheadSize;
    private readonly string _bulkheadDescription;
    private readonly ConcurrencyLimiter? _inFlight;

    // ApplyRateLimit is never called concurrently, so plain Dictionaries are safe.
    private readonly Dictionary<EndpointProfile, RateLimiter> _buckets = new();
    private readonly Dictionary<EndpointProfile, RateLimiter> _bulkheadsByEndpoint = new();

    /// <param name="maxInFlight">The most calls in flight at once, across all endpoints.</param>
    /// <param name="bulkheads">Also cap each endpoint's calls in flight at its share of <paramref name="maxInFlight"/>.</param>
    /// <param name="totalRatePerSecond">
    /// The sum of every endpoint's rate limit, used to work out each endpoint's bulkhead share.
    /// Only needed with <paramref name="bulkheads"/>.
    /// </param>
    public GuardedLimiter(int maxInFlight, bool bulkheads = false, int totalRatePerSecond = 0)
    {
        if (bulkheads && totalRatePerSecond <= 0)
        {
            throw new ArgumentException("Bulkheads need the endpoints' total rate limit.", nameof(totalRatePerSecond));
        }

        _maxInFlight = maxInFlight;
        _bulkheadSize = bulkheads ? e => Math.Max(1, maxInFlight * e.RateLimitPerSecond / totalRatePerSecond) : null;
        _bulkheadDescription = bulkheads ? ", bulkheads" : "";
        _inFlight = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = maxInFlight,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = int.MaxValue,
        });
    }

    private GuardedLimiter(SeatRule seats)
    {
        _bulkheadSize = e => seats.SeatsFor(e);
        _bulkheadDescription = $"per-endpoint caps={seats.Describe()}";
    }

    /// <summary>
    /// A cap on each endpoint's calls in flight, sized by <paramref name="seats"/>, plus the token buckets; no cap
    /// across endpoints.
    /// </summary>
    public static GuardedLimiter PerEndpointCaps(SeatRule seats) => new(seats);

    public RateLimitingResult<TResult> ApplyRateLimit<TResult>(
        EndpointProfile endpoint,
        Func<CancellationToken, Task<TResult>> taskFactory,
        CancellationToken cancellationToken)
    {
        // Read before this request queues, so it describes the load the request arrived into.
        var stats = _inFlight?.GetStatistics();
        var warm = stats is not null
                   && (stats.CurrentQueuedCount > 0 || stats.CurrentAvailablePermits < _maxInFlight * 0.2);

        return new RateLimitingResult<TResult>
        {
            // Runs synchronously up to the first wait, so with everything available the call starts right away.
            Task = RunAsync(BulkheadFor(endpoint), BucketFor(endpoint), taskFactory, cancellationToken),
            Temperature = warm ? SystemTemperature.Warm : SystemTemperature.Cool,
        };
    }

    private async Task<TResult> RunAsync<TResult>(
        RateLimiter? bulkhead,
        RateLimiter? bucket,
        Func<CancellationToken, Task<TResult>> taskFactory,
        CancellationToken cancellationToken)
    {
        // Each lease is released when this method finishes: after the call completes, or as soon as a later wait
        // is cancelled. A token bucket's lease holds nothing, so releasing it early or late makes no difference.
        using var bulkheadLease = bulkhead is null ? null : await AcquireAsync(bulkhead, cancellationToken);
        using var slotLease = _inFlight is null ? null : await AcquireAsync(_inFlight, cancellationToken);
        using var tokenLease = bucket is null ? null : await AcquireAsync(bucket, cancellationToken);
        return await taskFactory(cancellationToken);
    }

    /// <exception cref="OperationCanceledException">Cancelled while waiting; the request leaves the queue.</exception>
    /// <exception cref="RateLimitRejectedException">The limiter refused the request (its queue was full).</exception>
    private static async ValueTask<RateLimitLease> AcquireAsync(RateLimiter limiter, CancellationToken cancellationToken)
    {
        var lease = await limiter.AcquireAsync(1, cancellationToken);
        if (!lease.IsAcquired)
        {
            lease.Dispose();
            throw new RateLimitRejectedException();
        }
        return lease;
    }

    private RateLimiter? BucketFor(EndpointProfile endpoint)
    {
        if (endpoint.RateLimitPerSecond <= 0)
        {
            return null;
        }

        if (!_buckets.TryGetValue(endpoint, out var bucket))
        {
            _buckets[endpoint] = bucket = new TokenBucketRateLimiter(TokenBucketLimiter.BucketOptions(endpoint.RateLimitPerSecond));
        }
        return bucket;
    }

    private RateLimiter? BulkheadFor(EndpointProfile endpoint)
    {
        if (_bulkheadSize is null || endpoint.RateLimitPerSecond <= 0)
        {
            return null;
        }

        if (!_bulkheadsByEndpoint.TryGetValue(endpoint, out var bulkhead))
        {
            _bulkheadsByEndpoint[endpoint] = bulkhead = new ConcurrencyLimiter(new ConcurrencyLimiterOptions
            {
                PermitLimit = _bulkheadSize(endpoint),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = int.MaxValue,
            });
        }
        return bulkhead;
    }

    public override string ToString() => _inFlight is null
        ? $"Capped({_bulkheadDescription}, token buckets)"
        : $"Guarded(max in flight={_maxInFlight}{_bulkheadDescription})";
}
