namespace ConcurrencyLimits;

/// <summary>
/// A workload to run: which requests are made, against which fake API, and how the results are summarised.
/// </summary>
public interface IScenario
{
    /// <summary>One line describing the workload and the API's settings, shown in the run's header.</summary>
    string Description { get; }

    /// <summary>
    /// Creates every request as a submission grouped into units. Nothing starts here: a request only goes
    /// to <paramref name="rateLimiter"/> when the dispatcher invokes its submission.
    /// </summary>
    /// <param name="cancellationToken">Cancelled if the whole run is abandoned.</param>
    IReadOnlyList<WorkUnit> BuildUnits(IRateLimiter rateLimiter, CancellationToken cancellationToken);

    /// <summary>Waits for every submitted request to finish and tallies the results. Never throws for a failed request.</summary>
    Task WaitForCompletionAsync();

    /// <summary>Prints the scenario's results. Called after <see cref="WaitForCompletionAsync"/>.</summary>
    void PrintSummary();
}
