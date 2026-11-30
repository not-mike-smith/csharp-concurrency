using System.Diagnostics;

namespace ConcurrencyLimits;

/// <summary>
/// One endpoint of a fake vendor API. It never answers 429: past its capacity it degrades as its
/// <see cref="IEndpointHealthModel"/> decides. It records the arrival time of every call, so a run can check
/// afterwards whether the advertised rate limit was respected.
/// </summary>
public sealed class FakeEndpoint
{
    private readonly IEndpointHealthModel _healthModel;
    private readonly object _lock = new();
    private readonly long _createdAt = Stopwatch.GetTimestamp();

    // Arrival times (time since creation), in order. _windowStart is the first arrival still inside the load window.
    private readonly List<TimeSpan> _arrivals = new();
    private int _windowStart;
    private int _inFlight;
    private int _peakInFlight;

    public FakeEndpoint(EndpointProfile profile, IEndpointHealthModel healthModel)
    {
        Profile = profile;
        _healthModel = healthModel;
    }

    public EndpointProfile Profile { get; }

    public int PeakInFlight
    {
        get { lock (_lock) { return _peakInFlight; } }
    }

    public EndpointHealth Health
    {
        get { lock (_lock) { return TransitionsUntil(Now()).LastOrDefault().To; } }
    }

    /// <summary>
    /// Handles one call. <paramref name="connectionClosed"/> is cancelled when the client hangs up, for example
    /// on timeout; the endpoint then stops working on the call and the returned task is cancelled.
    /// </summary>
    public async Task<ApiResult> HandleAsync(Guid requestId, CancellationToken connectionClosed)
    {
        CallPlan plan;
        lock (_lock)
        {
            var now = Now();
            _arrivals.Add(now);
            while (now - _arrivals[_windowStart] >= _healthModel.LoadWindow)
            {
                _windowStart++;
            }

            _inFlight++;
            _peakInFlight = Math.Max(_peakInFlight, _inFlight);

            // What the capacity allows in one load window; 0 means unlimited.
            var allowedInWindow = Profile.CapacityPerSecond * _healthModel.LoadWindow.TotalSeconds;
            var rate = allowedInWindow > 0 ? (_arrivals.Count - _windowStart) / allowedInWindow : 0;

            // A pending recovery is recorded by PlanCall below, so it gets logged with the rest.
            var transitionsBefore = _healthModel.Transitions.Count;
            plan = _healthModel.PlanCall(new EndpointLoad(rate, _inFlight), now);
            for (var i = transitionsBefore; i < _healthModel.Transitions.Count; i++)
            {
                var t = _healthModel.Transitions[i];
                LogHelper.LogToFile($"{Profile.Name} is now {t.To} (load {t.Rate:F2} at {t.At.TotalSeconds:F2}s)");
            }
        }

        try
        {
            await Task.Delay(plan.Latency, connectionClosed);
            if (plan.ServerError)
            {
                return ApiResult.ServerError;
            }
            return requestId.ToString().EndsWith("00") ? ApiResult.Over400 : ApiResult.Ok; // ~0.4% fail
        }
        finally
        {
            lock (_lock)
            {
                _inFlight--;
            }
        }
    }

    /// <summary>The most calls that arrived within any period of length <paramref name="window"/>.</summary>
    public int MaxArrivalsInWindow(TimeSpan window)
    {
        lock (_lock)
        {
            var max = 0;
            var start = 0;
            for (var end = 0; end < _arrivals.Count; end++)
            {
                while (_arrivals[end] - _arrivals[start] >= window)
                {
                    start++;
                }
                max = Math.Max(max, end - start + 1);
            }
            return max;
        }
    }

    /// <summary>How long the endpoint has spent in each health state so far.</summary>
    public IReadOnlyDictionary<EndpointHealth, TimeSpan> TimeInHealth()
    {
        lock (_lock)
        {
            var now = Now();
            var totals = Enum.GetValues<EndpointHealth>().ToDictionary(h => h, _ => TimeSpan.Zero);
            var health = EndpointHealth.Healthy;
            var since = TimeSpan.Zero;
            foreach (var transition in TransitionsUntil(now))
            {
                totals[health] += transition.At - since;
                (health, since) = (transition.To, transition.At);
            }
            totals[health] += now - since;
            return totals;
        }
    }

    /// <summary>Recorded transitions plus any that has happened since with no call arriving to record it. Call under the lock.</summary>
    private IEnumerable<HealthTransition> TransitionsUntil(TimeSpan now)
    {
        var pending = _healthModel.PendingTransition(now);
        return pending is { } transition ? _healthModel.Transitions.Append(transition) : _healthModel.Transitions;
    }

    private TimeSpan Now() => Stopwatch.GetElapsedTime(_createdAt);
}
