using System.Diagnostics;
using System.Globalization;

namespace ConcurrencyLimits;

/// <summary>
/// The real process's fan-out: processing one element makes 30 calls to 10 vendor endpoints, and each endpoint has
/// an advertised rate limit the vendor won't enforce with 429s. All calls come from one client process with a
/// limited number of file descriptors. Every element is one unit, so <c>--batch-size</c> counts elements.
/// <para>
/// There are no retries: an element fails as soon as any of its calls doesn't return Ok. Its cancellation token
/// is then cancelled, so a rate limiter that honours it can drop the element's calls that haven't been sent yet.
/// </para>
/// </summary>
public sealed class FanOutScenario : IScenario
{
    /// <summary>The vendor's rule as we understand it: no more than 5 s worth of requests within any 5 s.</summary>
    public static readonly TimeSpan ComplianceWindow = TimeSpan.FromSeconds(5);

    public const string DefaultProfileName = "default";

    /// <summary>
    /// The endpoints and how often each element calls them. In both, E1–E3 allow 60/s and E4–E10 are called once
    /// and allow 10/s. <c>default</c> is the real process (30 calls per element); <c>grown</c> is the same code after a
    /// change that adds 5 more calls to the busy endpoints (35 per element). <c>thirteen</c> is a wider process:
    /// 13 endpoints, all allowing 20/s, with E1 called 16 times per element, E2 4 times and E3–E13 once (31 calls).
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<EndpointProfile>> Profiles { get; } =
        new Dictionary<string, IReadOnlyList<EndpointProfile>>(StringComparer.OrdinalIgnoreCase)
        {
            [DefaultProfileName] = Profile(8, 8, 7),
            ["grown"] = Profile(10, 9, 9),
            ["thirteen"] =
            [
                new("E1") { CallsPerElement = 16, RateLimitPerSecond = 20 },
                new("E2") { CallsPerElement = 4, RateLimitPerSecond = 20 },
                .. Enumerable.Range(3, 11).Select(i => new EndpointProfile($"E{i}") { CallsPerElement = 1, RateLimitPerSecond = 20 }),
            ],
        };

    private static IReadOnlyList<EndpointProfile> Profile(int e1, int e2, int e3) =>
    [
        new("E1") { CallsPerElement = e1, RateLimitPerSecond = 60 },
        new("E2") { CallsPerElement = e2, RateLimitPerSecond = 60 },
        new("E3") { CallsPerElement = e3, RateLimitPerSecond = 60 },
        .. Enumerable.Range(4, 7).Select(i => new EndpointProfile($"E{i}") { CallsPerElement = 1, RateLimitPerSecond = 10 }),
    ];

    private readonly int _elementCount;
    private readonly string _profileName;
    private readonly double _latencyScale;
    private readonly double _capacityFactor;
    private readonly TimeSpan _minLatency;
    private readonly TimeSpan _maxLatency;
    private readonly FakeClientHost _host;
    private readonly EndpointRun[] _endpoints;
    private readonly int _callsPerElement;
    private ElementRun[] _elements = [];

    // One per submission attempt; awaited before tallying so every element's failed flag is final.
    private readonly List<Task> _failureWatchers = new();

    private long _firstSubmittedAt;
    private TimeSpan _elapsed;
    private int _wasted;

    public FanOutScenario(RunOptions options)
    {
        _elementCount = options.Elements;
        _profileName = options.Profile;
        var profiles = Profiles[options.Profile];
        _latencyScale = options.LatencyScale;
        _capacityFactor = options.CapacityFactor;
        _minLatency = options.MinLatency;
        _maxLatency = options.MaxLatency;
        _host = new FakeClientHost(options.FdLimit, options.FdReserved, TimeSpan.FromMilliseconds(options.TimeoutMs));
        _endpoints = profiles
            .Select(p => p with { CapacityFactor = options.CapacityFactor })
            .Select(p => new EndpointRun(new FakeEndpoint(p, new DegradingHealthModel(options.LatencyScale, minLatency: options.MinLatency, maxLatency: options.MaxLatency)), _elementCount))
            .ToArray();
        _callsPerElement = profiles.Sum(p => p.CallsPerElement);
    }

    public string Description =>
        $"Fan-out ({_profileName}): {_elementCount} elements x {_callsPerElement} calls to {_endpoints.Length} endpoints, " +
        $"FDs: {_host.FdLimit} ({_host.FdReserved} reserved), timeout: {_host.Timeout.TotalMilliseconds}ms, " +
        $"latency {_minLatency.TotalMilliseconds}-{_maxLatency.TotalMilliseconds}ms x{_latencyScale.ToString(CultureInfo.InvariantCulture)}, capacity x{_capacityFactor.ToString(CultureInfo.InvariantCulture)}";

    public IReadOnlyList<WorkUnit> BuildUnits(IRateLimiter rateLimiter, CancellationToken cancellationToken)
    {
        EventLog.Write("meta", value: _host.FdLimit, detail: "fd_limit");
        EventLog.Write("meta", value: _host.FdReserved, detail: "fd_reserved");
        EventLog.Write("meta", value: _host.Timeout.TotalMilliseconds, detail: "timeout_ms");
        foreach (var endpoint in _endpoints)
        {
            EventLog.Write("meta", endpoint.Profile.Name, value: endpoint.Profile.RateLimitPerSecond, detail: "rate_limit");
            EventLog.Write("meta", endpoint.Profile.Name, value: endpoint.Profile.CapacityPerSecond, detail: "capacity");
            EventLog.Write("meta", endpoint.Profile.Name, value: endpoint.Profile.CallsPerElement, detail: "calls_per_element");
        }

        _elements = new ElementRun[_elementCount];
        var units = new List<WorkUnit>(_elementCount);
        for (var e = 0; e < _elementCount; e++)
        {
            var element = _elements[e] = new ElementRun(e, _callsPerElement, cancellationToken);
            var submissions = new List<Func<Submission>>(_callsPerElement);
            var call = 0;
            foreach (var endpoint in _endpoints)
            {
                for (var k = 0; k < endpoint.Profile.CallsPerElement; k++)
                {
                    var request = new CallRef(element, call++, endpoint, e * endpoint.Profile.CallsPerElement + k, Guid.NewGuid());
                    submissions.Add(() => Submit(rateLimiter, request));
                }
            }
            units.Add(new WorkUnit(e, submissions));
        }
        return units;
    }

    // Dispatchers invoke submissions one at a time, so the slot updates here never run concurrently.
    // Submitting the same call again (a retry) replaces its earlier attempt, so only the last attempt is tallied.
    private Submission Submit(IRateLimiter rateLimiter, CallRef call)
    {
        Interlocked.CompareExchange(ref _firstSubmittedAt, Stopwatch.GetTimestamp(), 0);
        var submittedAt = Stopwatch.GetTimestamp();
        EventLog.Write("submit", call.Endpoint.Profile.Name, call.RequestId, call.Element.Index);
        var result = rateLimiter.ApplyRateLimit(
            call.Endpoint.Profile,
            ct => Send(call, submittedAt, ct),
            call.Element.Cancellation.Token);

        call.Endpoint.Tasks[call.EndpointSlot] = result.Task;
        call.Element.Tasks[call.ElementSlot] = result.Task;
        _failureWatchers.Add(FailElementIfCallFailsAsync(call, result.Task));
        return new Submission(call.Endpoint.Profile, result.Task, result.Temperature);
    }

    /// <summary>The task factory handed to the rate limiter: invoking it sends the call.</summary>
    private Task<ApiResult> Send(CallRef call, long submittedAt, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.GetElapsedTime(submittedAt);
        call.Endpoint.RecordRelease(call.EndpointSlot, waited);
        EventLog.Write("release", call.Endpoint.Profile.Name, call.RequestId, call.Element.Index, waited.TotalMilliseconds);

        // Going out even though its element has already failed: it costs vendor budget and a socket for nothing.
        // (A call released with an already-cancelled token is dropped by the host without opening a socket.)
        if (call.Element.HasFailed && !cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref _wasted);
        }
        return _host.SendAsync(call.Endpoint.Endpoint, call.RequestId, cancellationToken);
    }

    private static async Task FailElementIfCallFailsAsync(CallRef call, Task<ApiResult> task)
    {
        string? reason;
        try
        {
            var result = await task;
            reason = result == ApiResult.Ok ? null : result.ToString();
        }
        catch (OperationCanceledException)
        {
            // Cancelled because the element (or the run) was already abandoned; not a new failure.
            reason = null;
        }
        catch (Exception ex)
        {
            reason = ex.GetType().Name;
        }

        if (reason is not null)
        {
            call.Element.Fail($"{call.Endpoint.Profile.Name} {reason}");
        }
        else if (task.IsCompletedSuccessfully)
        {
            call.Element.RecordOk();
        }
    }

    public async Task WaitForCompletionAsync()
    {
        foreach (var endpoint in _endpoints)
        {
            await endpoint.TallyAsync();
        }

        // The watchers never throw; this just makes sure they've all finished before anything reads HasFailed.
        await Task.WhenAll(_failureWatchers);

        foreach (var endpoint in _endpoints)
        {
            endpoint.Endpoint.WritePendingHealthEvent();
        }

        if (_firstSubmittedAt != 0)
        {
            _elapsed = Stopwatch.GetElapsedTime(_firstSubmittedAt);
        }

        foreach (var element in _elements)
        {
            element.Cancellation.Dispose();
        }
    }

    public void PrintSummary()
    {
        var complete = _elements.Count(e => e.Tasks.All(t => t is { IsCompletedSuccessfully: true, Result: ApiResult.Ok }));
        var failed = _elements.Count(e => e.HasFailed);
        var notFinished = _elementCount - complete - failed;
        var perSecond = _elapsed > TimeSpan.Zero ? complete / _elapsed.TotalSeconds : 0;
        var released = _endpoints.Sum(e => e.Released);
        var arrived = _endpoints.Sum(e => e.Endpoint.Arrivals);
        var dropped = _endpoints.Sum(e => e.DroppedBeforeRelease);
        var cancelledAfterRelease = _endpoints.Sum(e => e.Outcome.Cancelled) - dropped;

        LogHelper.Log($"Peak FDs in use: {_host.PeakFdsInUse} / {_host.FdLimit} ({_host.FdReserved} reserved by the platform)");
        LogHelper.Log($"Elements: complete={complete}, failed={failed}{(notFinished > 0 ? $", INCOMPLETE={notFinished}" : "")} " +
                      $"({perSecond:F2} complete elements/s)");
        LogHelper.Log($"Calls: released by the limiter={released}, reached the vendor={arrived}, " +
                      $"dropped by the limiter={dropped}, cancelled after release={cancelledAfterRelease}");
        LogHelper.Log($"Wasted calls: {_wasted} (sent to the vendor after their element had already failed)");

        LogHelper.Log("");
        LogHelper.Log("Traffic    Limit  Arrived  Most in 1s  Most in 5s (allowed)  Limiter wait mean/p95   Healthy/Strained/Down");
        var violations = 0;
        foreach (var e in _endpoints)
        {
            var limit = e.Profile.RateLimitPerSecond;
            var in1s = e.Endpoint.MaxArrivalsInWindow(TimeSpan.FromSeconds(1));
            var in5s = e.Endpoint.MaxArrivalsInWindow(ComplianceWindow);
            var allowed5s = (int)(limit * ComplianceWindow.TotalSeconds);
            var ok = in5s <= allowed5s;
            violations += ok ? 0 : 1;
            var health = e.Endpoint.TimeInHealth();
            LogHelper.Log(
                $"{e.Profile.Name,-8} {limit,4}/s {e.Endpoint.Arrivals,8} {in1s,11} {in5s,7} ({allowed5s,3}) {(ok ? "ok  " : "OVER")}" +
                $"  {Seconds(e.MeanWait),8} / {Seconds(e.P95Wait),-8}" +
                $"   {Seconds(health[EndpointHealth.Healthy])}/{Seconds(health[EndpointHealth.Strained])}/{Seconds(health[EndpointHealth.Down])}");
        }

        LogHelper.Log("");
        LogHelper.Log("Results       Ok  Timeout  Over400  ServerError  Threw  Cancelled");
        foreach (var e in _endpoints)
        {
            var o = e.Outcome;
            LogHelper.Log(
                $"{e.Profile.Name,-8} {o.Results.GetValueOrDefault(ApiResult.Ok),7} {o.Results.GetValueOrDefault(ApiResult.Timeout),8} " +
                $"{o.Results.GetValueOrDefault(ApiResult.Over400),8} {o.Results.GetValueOrDefault(ApiResult.ServerError),12} " +
                $"{o.Exceptions.Values.Sum(),6} {o.Cancelled,10}{(o.NeverSubmitted > 0 ? $"  NEVER SUBMITTED={o.NeverSubmitted}" : "")}");
        }

        var exceptions = _endpoints
            .SelectMany(e => e.Outcome.Exceptions)
            .GroupBy(kv => kv.Key, kv => kv.Value)
            .Select(g => (Exception: g.Key, Count: g.Sum()))
            .OrderByDescending(x => x.Count)
            .ToList();
        if (exceptions.Count > 0)
        {
            LogHelper.Log("Threw:");
            foreach (var (exception, count) in exceptions)
            {
                LogHelper.Log($"    {count} x {exception}");
            }
        }

        LogHelper.Log("");
        LogHelper.Log(violations == 0
            ? $"Vendor limits: RESPECTED (no endpoint got more than {ComplianceWindow.TotalSeconds:0} s worth of calls in any {ComplianceWindow.TotalSeconds:0} s)"
            : $"Vendor limits: VIOLATED on {violations} endpoint(s)");

        static string Seconds(TimeSpan t) => $"{t.TotalSeconds:F1}s";
    }

    private sealed record CallRef(ElementRun Element, int ElementSlot, EndpointRun Endpoint, int EndpointSlot, Guid RequestId);

    private sealed class ElementRun(int index, int calls, CancellationToken runToken)
    {
        private int _failed;
        private int _okCalls;

        public int Index => index;

        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(runToken);
        public Task<ApiResult>?[] Tasks { get; } = new Task<ApiResult>?[calls];
        public bool HasFailed => Volatile.Read(ref _failed) == 1;

        /// <summary>Marks the element failed (once) and cancels its token so unsent calls can be dropped.</summary>
        public void Fail(string reason)
        {
            if (Interlocked.Exchange(ref _failed, 1) == 0)
            {
                LogHelper.LogToFile($"Element {index} failed ({reason}); cancelling its remaining calls");
                EventLog.Write("element_failed", element: index, detail: reason);
                Cancellation.Cancel();
            }
        }

        /// <summary>Counts a call that returned Ok; the last one completes the element. Assumes no retries.</summary>
        public void RecordOk()
        {
            if (Interlocked.Increment(ref _okCalls) == calls && !HasFailed)
            {
                EventLog.Write("element_ok", element: index);
            }
        }
    }

    private sealed class EndpointRun(FakeEndpoint endpoint, int elementCount)
    {
        private readonly object _lock = new();
        private readonly List<TimeSpan> _waits = new();
        private readonly bool[] _released = new bool[elementCount * endpoint.Profile.CallsPerElement];

        public FakeEndpoint Endpoint { get; } = endpoint;
        public EndpointProfile Profile => Endpoint.Profile;

        // One slot per call to this endpoint; a slot stays null until the dispatcher submits that call.
        public Task<ApiResult>?[] Tasks { get; } = new Task<ApiResult>?[elementCount * endpoint.Profile.CallsPerElement];

        public Outcome Outcome { get; private set; } = new();
        /// <summary>Times the rate limiter invoked the factory for a call to this endpoint.</summary>
        public int Released { get; private set; }

        /// <summary>Calls cancelled while the rate limiter still held them, so they were never sent.</summary>
        public int DroppedBeforeRelease { get; private set; }
        public TimeSpan MeanWait { get; private set; }
        public TimeSpan P95Wait { get; private set; }

        /// <summary>Called on whatever thread the rate limiter invokes the factory from.</summary>
        public void RecordRelease(int slot, TimeSpan waitedInLimiter)
        {
            lock (_lock)
            {
                _released[slot] = true;
                _waits.Add(waitedInLimiter);
            }
        }

        public async Task TallyAsync()
        {
            Outcome = await Outcome.TallyAsync(Tasks, result => result);
            lock (_lock)
            {
                Released = _waits.Count;
                DroppedBeforeRelease = Tasks.Where((t, i) => t is { IsCanceled: true } && !_released[i]).Count();
                if (_waits.Count > 0)
                {
                    var sorted = _waits.Order().ToList();
                    MeanWait = TimeSpan.FromTicks((long)sorted.Average(w => w.Ticks));
                    P95Wait = sorted[(int)Math.Ceiling(sorted.Count * 0.95) - 1];
                }
            }
        }
    }
}
