using System.Threading.RateLimiting;

namespace ConcurrencyLimits;

/// <summary>
/// A queueing <see cref="TokenBucketRateLimiter"/> per endpoint, and nothing else. It paces requests smoothly and
/// drops queued requests whose token is cancelled, but like <see cref="SkiLift"/> it doesn't track calls in flight.
/// <para>
/// Each bucket holds a small burst (a tenth of a second's worth) and refills at the limit minus that burst, so
/// that burst + one second of refills never exceeds the limit: no endpoint gets more than its limit in any second.
/// For 60/s that is a burst of 6 and 54/s; for 10/s, a burst of 1 and 9/s.
/// </para>
/// Reports Cool when a token was available at once, and Warm when the request had to queue.
/// Endpoints without a rate limit are not limited.
/// </summary>
public sealed class TokenBucketLimiter : IRateLimiter
{
    // ApplyRateLimit is never called concurrently, so a plain Dictionary is safe.
    private readonly Dictionary<EndpointProfile, RateLimiter> _buckets = new();

    public RateLimitingResult<TResult> ApplyRateLimit<TResult>(
        EndpointProfile endpoint,
        Func<CancellationToken, Task<TResult>> taskFactory,
        CancellationToken cancellationToken)
    {
        if (endpoint.RateLimitPerSecond <= 0)
        {
            return new RateLimitingResult<TResult> { Task = taskFactory(cancellationToken), Temperature = SystemTemperature.Cool };
        }

        var bucket = BucketFor(endpoint);

        // AttemptAcquire never jumps the queue: with requests already waiting, it fails.
        using (var lease = bucket.AttemptAcquire())
        {
            if (lease.IsAcquired)
            {
                return new RateLimitingResult<TResult> { Task = taskFactory(cancellationToken), Temperature = SystemTemperature.Cool };
            }
        }

        return new RateLimitingResult<TResult>
        {
            Task = WaitThenSendAsync(bucket, taskFactory, cancellationToken),
            Temperature = SystemTemperature.Warm,
        };
    }

    /// <summary>The bucket settings for a limit, shared with the guarded limiter.</summary>
    public static TokenBucketRateLimiterOptions BucketOptions(int ratePerSecond)
    {
        var burst = Math.Max(1, ratePerSecond / 10);
        return new TokenBucketRateLimiterOptions
        {
            TokenLimit = burst,
            TokensPerPeriod = burst,
            // burst tokens every burst / (rate − burst) seconds = (rate − burst) per second.
            ReplenishmentPeriod = TimeSpan.FromSeconds((double)burst / (ratePerSecond - burst)),
            AutoReplenishment = true,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = int.MaxValue,
        };
    }

    private RateLimiter BucketFor(EndpointProfile endpoint)
    {
        if (!_buckets.TryGetValue(endpoint, out var bucket))
        {
            _buckets[endpoint] = bucket = new TokenBucketRateLimiter(BucketOptions(endpoint.RateLimitPerSecond));
        }
        return bucket;
    }

    private static async Task<TResult> WaitThenSendAsync<TResult>(
        RateLimiter bucket, Func<CancellationToken, Task<TResult>> taskFactory, CancellationToken cancellationToken)
    {
        // Throws OperationCanceledException, leaving the queue, if the request is cancelled while waiting.
        using var lease = await bucket.AcquireAsync(1, cancellationToken);
        if (!lease.IsAcquired)
        {
            throw new RateLimitRejectedException();
        }

        return await taskFactory(cancellationToken);
    }

    public override string ToString() => "TokenBucket(burst = limit/10, refill = limit − burst)";
}

/// <summary>Thrown when a rate limiter refuses a request outright instead of queueing it.</summary>
public sealed class RateLimitRejectedException() : Exception("Rejected by the rate limiter");
