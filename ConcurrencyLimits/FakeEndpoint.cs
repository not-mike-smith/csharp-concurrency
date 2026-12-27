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

    // Arrival times (time since creation), in order, and the first arrival still inside each load window.
    private readonly List<TimeSpan> _arrivals = new();
    private int _shortWindowStart;
    private int _longWindowStart;
    private int _inFlight;
    private int _peakInFlight;

    public FakeEndpoint(EndpointProfile profile, IEndpointHealthModel healthModel)
    {
        Profile = profile;
        _healthModel = healthModel;
    }

    public EndpointProfile Profile { get; }

    /// <summary>Calls that have reached this endpoint.</summary>
    public int Arrivals
    {
        get { lock (_lock) { return _arrivals.Count; } }
    }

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
            _inFlight++;
            _peakInFlight = Math.Max(_peakInFlight, _inFlight);
            var load = new EndpointLoad(
                LoadOver(_healthModel.ShortWindow, ref _shortWindowStart, now),
                LoadOver(_healthModel.LongWindow, ref _longWindowStart, now),
                _inFlight);

            // A pending recovery is recorded by PlanCall below, so it gets logged with the rest.
            var transitionsBefore = _healthModel.Transitions.Count;
            plan = _healthModel.PlanCall(load, now);
            for (var i = transitionsBefore; i < _healthModel.Transitions.Count; i++)
            {
                var t = _healthModel.Transitions[i];
                var cause = t.Load is { } l ? $"load {l}" : "recovered";
                LogHelper.LogToFile($"{Profile.Name} is now {t.To} at {t.At.TotalSeconds:F2}s ({cause})");
                WriteHealthEvent(t);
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

    /// <summary>
    /// Writes a health change that has happened but that no call has arrived to record (such as a recovery after
    /// the last call), so the event log shows it. Call once, at the end of a run.
    /// </summary>
    public void WritePendingHealthEvent()
    {
        lock (_lock)
        {
            if (_healthModel.PendingTransition(Now()) is { } pending)
            {
                WriteHealthEvent(pending);
            }
        }
    }

    // Dated when the change happened, which for a recovery can be before a call arrived to notice it.
    private void WriteHealthEvent(HealthTransition transition) =>
        EventLog.Write("health", Profile.Name, detail: transition.To.ToString(),
            timestamp: _createdAt + (long)(transition.At.TotalSeconds * Stopwatch.Frequency));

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

    /// <summary>
    /// Arrivals within <paramref name="window"/> of <paramref name="now"/>, divided by what the capacity allows in
    /// that window; 0 if the capacity is unlimited. Moves <paramref name="windowStart"/> past arrivals that have
    /// left the window. Call under the lock.
    /// </summary>
    private double LoadOver(TimeSpan window, ref int windowStart, TimeSpan now)
    {
        while (now - _arrivals[windowStart] >= window)
        {
            windowStart++;
        }

        var allowed = Profile.CapacityPerSecond * window.TotalSeconds;
        return allowed > 0 ? (_arrivals.Count - windowStart) / allowed : 0;
    }

    private TimeSpan Now() => Stopwatch.GetElapsedTime(_createdAt);
}
