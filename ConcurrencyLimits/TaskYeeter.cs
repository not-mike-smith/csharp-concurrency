namespace ConcurrencyLimits;

public class TaskYeeter : IRateLimiter
{
    public RateLimitingResult<TResult> ApplyRateLimit<TResult>(
        EndpointProfile endpoint,
        Func<CancellationToken, Task<TResult>> taskFactory,
        CancellationToken cancellationToken)
    {
        return new RateLimitingResult<TResult>
        {
            Task = taskFactory.Invoke(cancellationToken),
            Temperature = SystemTemperature.Cool
        };
    }

    public override string ToString() => "TaskYeeter";
}
