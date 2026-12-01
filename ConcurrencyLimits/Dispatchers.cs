namespace ConcurrencyLimits;

/// <summary>
/// A request that has been handed to the rate limiter: the endpoint it was for, the task to wait on,
/// and how hot the limiter said things were.
/// </summary>
public readonly record struct Submission(EndpointProfile Endpoint, Task Task, SystemTemperature Temperature);

/// <summary>
/// A group of requests that belong together, such as all the calls made while processing one element.
/// In the simple scenario every unit holds a single request.
/// </summary>
public sealed record WorkUnit(int Index, IReadOnlyList<Func<Submission>> Submissions);

/// <summary>Decides when requests get submitted to the rate limiter.</summary>
public interface IDispatcher
{
    /// <summary>
    /// Invokes every submission of every unit one at a time (never concurrently), like code that shares a
    /// single-threaded EF context would. Returns once everything has been submitted, not necessarily completed.
    /// Invoking a submission again retries it; only its last attempt counts in the results.
    /// </summary>
    Task DispatchAsync(IReadOnlyList<WorkUnit> units);
}

/// <summary>Theoretical zero point: submits everything immediately, as fast as the loop can go.</summary>
public class Dumptruck : IDispatcher
{
    public Task DispatchAsync(IReadOnlyList<WorkUnit> units)
    {
        foreach (var unit in units)
        {
            foreach (var submit in unit.Submissions)
            {
                submit();
            }
        }

        return Task.CompletedTask;
    }

    public override string ToString() => "Dumptruck";
}

/// <summary>
/// Submits units in fixed-size batches with a delay between batches, simulating periodic saves to the DB.
/// With <c>waitForBatch</c>, each batch's calls must all finish before the delay starts; without it, batches overlap.
/// </summary>
public class BatchDispatcher(int batchSize, TimeSpan delayBetweenBatches, bool waitForBatch) : IDispatcher
{
    public async Task DispatchAsync(IReadOnlyList<WorkUnit> units)
    {
        var batches = units.Chunk(batchSize).ToList();
        for (var b = 0; b < batches.Count; b++)
        {
            var submissions = batches[b].SelectMany(unit => unit.Submissions).ToList();
            LogHelper.LogToFile($"Starting batch {b + 1}/{batches.Count} ({batches[b].Length} units, {submissions.Count} requests)");
            EventLog.Write("batch_start", value: b + 1, detail: $"{batches[b].Length} units");
            var tasks = submissions.Select(submit => submit().Task).ToList();

            if (waitForBatch)
            {
                // Failures are tallied by the caller later; here we only need to know the batch is done.
                await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                LogHelper.LogToFile($"Batch {b + 1}/{batches.Count} finished");
                EventLog.Write("batch_end", value: b + 1);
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
