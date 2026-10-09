namespace ConcurrencyLimits;

public class TaskYeeter : IRateLimiter
{
    public RateLimitingResult<TResult> ApplyRateLimit<TResult>(Func<Task<TResult>> taskFactory)
    {
        return new RateLimitingResult<TResult>
        {
            Task = taskFactory.Invoke(),
            Temperature = SystemTemperature.Cool
        };
    }
}