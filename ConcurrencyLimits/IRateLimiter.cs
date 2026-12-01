namespace ConcurrencyLimits;

public interface IRateLimiter
{
    /// <summary>
    /// Decides whether and when <paramref name="taskFactory"/> is invoked; invoking it starts the API call.
    /// </summary>
    /// <param name="endpoint">The endpoint the request is for, so limits can be kept per endpoint.</param>
    /// <param name="taskFactory">Starts the API call. Pass it the token so a running call can be cancelled too.</param>
    /// <param name="cancellationToken">
    /// Cancelled when the request is no longer wanted. A limiter that is still holding the request should
    /// drop it without invoking the factory.
    /// </param>
    RateLimitingResult<TResult> ApplyRateLimit<TResult>(
        EndpointProfile endpoint,
        Func<CancellationToken, Task<TResult>> taskFactory,
        CancellationToken cancellationToken);
}
