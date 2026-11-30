namespace ConcurrencyLimits;

/// <summary>
/// An API endpoint that requests are sent to. Rate limiters receive it with every request,
/// so they can keep separate limits for each endpoint.
/// </summary>
public sealed record EndpointProfile(string Name)
{
    public override string ToString() => Name;
}
