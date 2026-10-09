namespace ConcurrencyLimits;

public interface IRateLimiter
{
    RateLimitingResult<TResult> ApplyRateLimit<TResult>(Func<Task<TResult>> taskFactory);
}