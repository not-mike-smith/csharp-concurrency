namespace ConcurrencyLimits;

/// <summary>
/// An API endpoint that requests are sent to. Rate limiters receive it with every request,
/// so they can keep separate limits for each endpoint.
/// </summary>
public sealed record EndpointProfile(string Name)
{
    /// <summary>How many times processing one element calls this endpoint (fan-out scenario only).</summary>
    public int CallsPerElement { get; init; } = 1;

    /// <summary>The rate limit the vendor told us to respect, in requests per second. 0 means none.</summary>
    public int RateLimitPerSecond { get; init; }

    /// <summary>
    /// The endpoint's real capacity as a fraction of <see cref="RateLimitPerSecond"/>. Below 1.0, the endpoint
    /// struggles even when its advertised limit is respected.
    /// </summary>
    public double CapacityFactor { get; init; } = 1.0;

    /// <summary>Requests per second the endpoint can really handle. 0 means unlimited.</summary>
    public double CapacityPerSecond => RateLimitPerSecond * CapacityFactor;

    public override string ToString() => Name;
}
