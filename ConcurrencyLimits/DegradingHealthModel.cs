namespace ConcurrencyLimits;

/// <summary>
/// An endpoint that degrades under load instead of answering 429:
/// <list type="bullet">
/// <item><b>Healthy</b>: normal latencies.</item>
/// <item><b>Strained</b> while more than one short window's worth of requests arrives within the short window
///   (1 s by default): slower and some calls get a 5xx, the more so the higher the load, up to a cap.</item>
/// <item><b>Down</b> once more than one long window's worth arrives within the long window (5 s by default):
///   calls hang until the client gives up. It recovers once <c>recovery</c> passes without the long window
///   being overloaded again.</item>
/// </list>
/// A client that never sends more than 5 s worth of requests in any 5 s can't take it down, but bursts
/// above 1 s worth in a second strain it.
/// </summary>
public sealed class DegradingHealthModel : IEndpointHealthModel
{
    public static readonly TimeSpan DefaultShortWindow = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan DefaultLongWindow = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultRecovery = TimeSpan.FromSeconds(15);

    /// <summary>Latency multiplier when strained is 1 + StrainSlowdown × overload²: 1.5× at load 1.25, 3× at 1.5.</summary>
    private const double StrainSlowdown = 8;

    /// <summary>Chance of a 5xx when strained is StrainErrorRate × overload: 5% at load 1.25, 10% at 1.5.</summary>
    private const double StrainErrorRate = 0.2;

    private readonly double _latencyScale;
    private readonly double _maxStrainOverload;
    private readonly TimeSpan _recovery;
    private readonly List<HealthTransition> _transitions = new();

    private EndpointHealth _health = EndpointHealth.Healthy;
    private TimeSpan _downUntil;

    /// <param name="latencyScale">Multiplies every latency, to simulate a slower API.</param>
    /// <param name="maxStrainOverload">
    /// Strain stops getting worse above load 1 + this. The default 0.5 caps it at 3× latency and 10% 5xx,
    /// so a large burst the vendor allows isn't punished absurdly.
    /// </param>
    public DegradingHealthModel(
        double latencyScale = 1.0,
        double maxStrainOverload = 0.5,
        TimeSpan? shortWindow = null,
        TimeSpan? longWindow = null,
        TimeSpan? recovery = null)
    {
        _latencyScale = latencyScale;
        _maxStrainOverload = maxStrainOverload;
        ShortWindow = shortWindow ?? DefaultShortWindow;
        LongWindow = longWindow ?? DefaultLongWindow;
        _recovery = recovery ?? DefaultRecovery;
    }

    public TimeSpan ShortWindow { get; }
    public TimeSpan LongWindow { get; }

    public IReadOnlyList<HealthTransition> Transitions => _transitions;

    public HealthTransition? PendingTransition(TimeSpan now) =>
        _health == EndpointHealth.Down && now >= _downUntil
            ? new HealthTransition(_downUntil, EndpointHealth.Healthy, Load: null)
            : null;

    public CallPlan PlanCall(EndpointLoad load, TimeSpan now)
    {
        UpdateHealth(load, now);

        var overload = Math.Min(load.ShortRate - 1, _maxStrainOverload);
        return _health switch
        {
            EndpointHealth.Healthy => new CallPlan(LatencyCurve.Next() * _latencyScale, ServerError: false),
            EndpointHealth.Strained => new CallPlan(
                LatencyCurve.Next() * _latencyScale * (1 + StrainSlowdown * overload * overload),
                ServerError: Random.Shared.NextDouble() < StrainErrorRate * overload),
            _ => new CallPlan(Timeout.InfiniteTimeSpan, ServerError: false),
        };
    }

    private void UpdateHealth(EndpointLoad load, TimeSpan now)
    {
        if (_health == EndpointHealth.Down)
        {
            if (now < _downUntil)
            {
                // Still being hammered: the clock to recovery starts again.
                if (load.LongRate > 1)
                {
                    _downUntil = now + _recovery;
                }
                return;
            }

            // It recovered when the quiet period ended, which may have been before this call arrived.
            MoveTo(EndpointHealth.Healthy, _downUntil, load: null);
        }

        if (load.LongRate > 1)
        {
            MoveTo(EndpointHealth.Down, now, load);
            _downUntil = now + _recovery;
        }
        else if (load.ShortRate > 1)
        {
            if (_health != EndpointHealth.Strained)
            {
                MoveTo(EndpointHealth.Strained, now, load);
            }
        }
        else if (_health == EndpointHealth.Strained)
        {
            MoveTo(EndpointHealth.Healthy, now, load);
        }
    }

    private void MoveTo(EndpointHealth health, TimeSpan at, EndpointLoad? load)
    {
        _health = health;
        _transitions.Add(new HealthTransition(at, health, load));
    }
}
