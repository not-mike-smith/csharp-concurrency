namespace ConcurrencyLimits;

/// <summary>
/// An endpoint that degrades under load instead of answering 429:
/// <list type="bullet">
/// <item><b>Healthy</b> (load ≤ 1.0): normal latencies.</item>
/// <item><b>Strained</b> (load above 1.0): slower, the more so the higher the load, and some calls get a 5xx.</item>
/// <item><b>Down</b> (load above <c>downAbove</c>, or strained for <c>strainedForDown</c> without a break):
///   calls hang until the client gives up. It recovers once it has gone <c>recovery</c> without being overloaded.</item>
/// </list>
/// </summary>
public sealed class DegradingHealthModel(
    TimeSpan loadWindow,
    double latencyScale = 1.0,
    double downAbove = 1.5,
    TimeSpan? strainedForDown = null,
    TimeSpan? recovery = null) : IEndpointHealthModel
{
    public static readonly TimeSpan DefaultLoadWindow = TimeSpan.FromSeconds(5);

    /// <summary>Latency multiplier when strained is 1 + StrainSlowdown × (load − 1)²: 1.5× at load 1.25, 3× at 1.5.</summary>
    private const double StrainSlowdown = 8;

    /// <summary>Chance of a 5xx when strained is StrainErrorRate × (load − 1): 5% at load 1.25, 10% at 1.5.</summary>
    private const double StrainErrorRate = 0.2;

    private readonly TimeSpan _strainedForDown = strainedForDown ?? TimeSpan.FromSeconds(5);
    private readonly TimeSpan _recovery = recovery ?? TimeSpan.FromSeconds(15);
    private readonly List<HealthTransition> _transitions = new();

    private EndpointHealth _health = EndpointHealth.Healthy;
    private TimeSpan _strainedSince;
    private TimeSpan _downUntil;

    public TimeSpan LoadWindow { get; } = loadWindow;

    public IReadOnlyList<HealthTransition> Transitions => _transitions;

    public HealthTransition? PendingTransition(TimeSpan now) =>
        _health == EndpointHealth.Down && now >= _downUntil
            ? new HealthTransition(_downUntil, EndpointHealth.Healthy, Rate: 0)
            : null;

    public CallPlan PlanCall(EndpointLoad load, TimeSpan now)
    {
        UpdateHealth(load.Rate, now);

        var overload = load.Rate - 1;
        return _health switch
        {
            EndpointHealth.Healthy => new CallPlan(LatencyCurve.Next() * latencyScale, ServerError: false),
            EndpointHealth.Strained => new CallPlan(
                LatencyCurve.Next() * latencyScale * (1 + StrainSlowdown * overload * overload),
                ServerError: Random.Shared.NextDouble() < StrainErrorRate * overload),
            _ => new CallPlan(Timeout.InfiniteTimeSpan, ServerError: false),
        };
    }

    private void UpdateHealth(double rate, TimeSpan now)
    {
        if (_health == EndpointHealth.Down)
        {
            if (now < _downUntil)
            {
                // Still being hammered: the clock to recovery starts again.
                if (rate > 1)
                {
                    _downUntil = now + _recovery;
                }
                return;
            }

            // It recovered when the quiet period ended, which may have been before this call arrived.
            MoveTo(EndpointHealth.Healthy, _downUntil, rate);
        }

        if (rate > downAbove || (_health == EndpointHealth.Strained && now - _strainedSince >= _strainedForDown))
        {
            MoveTo(EndpointHealth.Down, now, rate);
            _downUntil = now + _recovery;
        }
        else if (rate > 1)
        {
            if (_health != EndpointHealth.Strained)
            {
                MoveTo(EndpointHealth.Strained, now, rate);
                _strainedSince = now;
            }
        }
        else if (_health == EndpointHealth.Strained)
        {
            MoveTo(EndpointHealth.Healthy, now, rate);
        }
    }

    private void MoveTo(EndpointHealth health, TimeSpan at, double rate)
    {
        _health = health;
        _transitions.Add(new HealthTransition(at, health, rate));
    }
}
