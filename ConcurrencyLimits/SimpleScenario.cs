namespace ConcurrencyLimits;

/// <summary>
/// The original workload: <c>count</c> requests to each of two methods on one <see cref="FakeApiService"/>,
/// which has a hard connection limit. Every request is its own unit.
/// </summary>
public sealed class SimpleScenario : IScenario
{
    private static readonly EndpointProfile Method1Endpoint = new("Method1");
    private static readonly EndpointProfile Method2Endpoint = new("Method2");

    private readonly int _count;
    private readonly FakeApiService _apiService;

    // One slot per request; a slot stays null until the dispatcher submits that request.
    private readonly Task<Method1Response>?[] _method1Tasks;
    private readonly Task<Method2Response>?[] _method2Tasks;

    private Outcome? _method1Outcome;
    private Outcome? _method2Outcome;

    public SimpleScenario(RunOptions options)
    {
        _count = options.Count;
        _apiService = new FakeApiService(options.MaxConnections, TimeSpan.FromMilliseconds(options.TimeoutMs));
        _method1Tasks = new Task<Method1Response>?[_count];
        _method2Tasks = new Task<Method2Response>?[_count];
    }

    public string Description =>
        $"Requests: {_count} x 2 methods, max connections: {_apiService.MaxNumberConnections}, timeout: {_apiService.Timeout.TotalMilliseconds}ms";

    public IReadOnlyList<WorkUnit> BuildUnits(IRateLimiter rateLimiter, CancellationToken cancellationToken)
    {
        var units = new List<WorkUnit>(_count * 2);
        for (var i = 0; i < _count; i++)
        {
            var index = i;

            var request1 = new Method1Request();
            AddUnit(() => Submit(Method1Endpoint, _ => _apiService.Method1(request1), _method1Tasks, index));

            var request2 = new Method2Request();
            AddUnit(() => Submit(Method2Endpoint, _ => _apiService.Method2(request2), _method2Tasks, index));
        }
        return units;

        void AddUnit(Func<Submission> submit) => units.Add(new WorkUnit(units.Count, [submit]));

        // Dispatchers invoke submissions one at a time, so these array updates never run concurrently.
        // Submitting the same request again (a retry) replaces its earlier attempt, so only the last attempt is tallied.
        Submission Submit<TResponse>(
            EndpointProfile endpoint, Func<CancellationToken, Task<TResponse>> taskFactory, Task<TResponse>?[] tasks, int index)
        {
            var result = rateLimiter.ApplyRateLimit(endpoint, taskFactory, cancellationToken);
            tasks[index] = result.Task;
            return new Submission(endpoint, result.Task, result.Temperature);
        }
    }

    public async Task WaitForCompletionAsync()
    {
        _method1Outcome = await Outcome.TallyAsync(_method1Tasks, response => response.Result);
        _method2Outcome = await Outcome.TallyAsync(_method2Tasks, response => response.Result);
    }

    public void PrintSummary()
    {
        LogHelper.Log($"Peak concurrent calls: {_apiService.PeakConcurrentCalls} / {_apiService.MaxNumberConnections}");
        _method1Outcome?.Print("Method1");
        _method2Outcome?.Print("Method2");
    }
}
