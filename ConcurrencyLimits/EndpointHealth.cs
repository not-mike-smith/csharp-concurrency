namespace ConcurrencyLimits;

public enum EndpointHealth : byte
{
    Healthy = 0,
    Strained = 1,
    Down = 2,
}

/// <summary>
/// How loaded an endpoint is when a call arrives. Each rate is the arrivals in a window divided by what the
/// endpoint's capacity allows in that window, so above 1.0 means more than it can handle. Both are always 0
/// for an endpoint with no capacity limit.
/// </summary>
/// <param name="ShortRate">Load over the model's <see cref="IEndpointHealthModel.ShortWindow"/>.</param>
/// <param name="LongRate">Load over the model's <see cref="IEndpointHealthModel.LongWindow"/>.</param>
/// <param name="InFlight">Calls the endpoint is working on, including the one just arrived.</param>
public readonly record struct EndpointLoad(double ShortRate, double LongRate, int InFlight)
{
    public override string ToString() => $"short {ShortRate:F2}, long {LongRate:F2}, in flight {InFlight}";
}

/// <summary>What the endpoint will do with one call.</summary>
/// <param name="Latency">How long until it responds. <see cref="Timeout.InfiniteTimeSpan"/> means it never does.</param>
/// <param name="ServerError">True if it responds with a 5xx instead of an answer.</param>
public readonly record struct CallPlan(TimeSpan Latency, bool ServerError);

/// <summary>
/// The endpoint's health changed to <paramref name="To"/> at <paramref name="At"/> (time since the endpoint was created).
/// <paramref name="Load"/> is the load seen by the call that caused it, or null if no call did (such as a recovery).
/// </summary>
public readonly record struct HealthTransition(TimeSpan At, EndpointHealth To, EndpointLoad? Load);

/// <summary>
/// Decides how an endpoint behaves under load. Each <see cref="FakeEndpoint"/> has its own instance,
/// and only calls it while holding a lock, so implementations don't need to be thread-safe.
/// </summary>
public interface IEndpointHealthModel
{
    /// <summary>The window <see cref="EndpointLoad.ShortRate"/> is measured over.</summary>
    TimeSpan ShortWindow { get; }

    /// <summary>The window <see cref="EndpointLoad.LongRate"/> is measured over.</summary>
    TimeSpan LongWindow { get; }

    /// <summary>Called once for each arriving call, in arrival order. Updates the health and plans the call.</summary>
    /// <param name="now">Time since the endpoint was created.</param>
    CallPlan PlanCall(EndpointLoad load, TimeSpan now);

    /// <summary>Every change of health recorded so far, oldest first. The endpoint starts Healthy at time zero.</summary>
    IReadOnlyList<HealthTransition> Transitions { get; }

    /// <summary>
    /// A change of health that has happened by <paramref name="now"/> but isn't in <see cref="Transitions"/> yet,
    /// because no call has arrived since (such as recovering after a quiet period). Null if there is none.
    /// </summary>
    HealthTransition? PendingTransition(TimeSpan now);
}
