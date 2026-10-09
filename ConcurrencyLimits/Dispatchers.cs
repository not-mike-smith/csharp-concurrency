namespace ConcurrencyLimits;

/// <summary>A request that has been handed to the rate limiter: the task to wait on, and how hot the limiter said things were.</summary>
public readonly record struct Submission(Task Task, SystemTemperature Temperature);

/// <summary>Decides when requests get submitted to the rate limiter.</summary>
public interface IDispatcher
{
    /// <summary>
    /// Invokes every submission one at a time (never concurrently), like code that shares a single-threaded
    /// EF context would. Returns once everything has been submitted, not necessarily completed.
    /// Invoking a submission again retries it; only its last attempt counts in the results.
    /// </summary>
    Task DispatchAsync(IReadOnlyList<Func<Submission>> submissions);
}

/// <summary>Theoretical zero point: submits everything immediately, as fast as the loop can go.</summary>
public class Dumptruck : IDispatcher
{
    public Task DispatchAsync(IReadOnlyList<Func<Submission>> submissions)
    {
        foreach (var submit in submissions)
        {
            submit();
        }

        return Task.CompletedTask;
    }

    public override string ToString() => "Dumptruck";
}

/// <summary>
/// Submits requests in fixed-size batches with a delay between batches, simulating periodic saves to the DB.
/// With <c>waitForBatch</c>, each batch's calls must all finish before the delay starts; without it, batches overlap.
/// </summary>
public class BatchDispatcher(int batchSize, TimeSpan delayBetweenBatches, bool waitForBatch) : IDispatcher
{
    public async Task DispatchAsync(IReadOnlyList<Func<Submission>> submissions)
    {
        var batches = submissions.Chunk(batchSize).ToList();
        for (var b = 0; b < batches.Count; b++)
        {
            LogHelper.LogToFile($"Starting batch {b + 1}/{batches.Count} ({batches[b].Length} requests)");
            var tasks = batches[b].Select(submit => submit().Task).ToList();

            if (waitForBatch)
            {
                // Failures are tallied by the caller later; here we only need to know the batch is done.
                await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                LogHelper.LogToFile($"Batch {b + 1}/{batches.Count} finished");
            }

            if (b < batches.Count - 1)
            {
                await Task.Delay(delayBetweenBatches);
            }
        }
    }

    public override string ToString() =>
        $"Batch(size={batchSize}, delay={delayBetweenBatches.TotalMilliseconds}ms, {(waitForBatch ? "waits for each batch" : "doesn't wait")})";
}
