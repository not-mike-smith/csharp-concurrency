using System.Diagnostics;
using ConcurrencyLimits;

var limiters = new Dictionary<string, Func<RunOptions, IRateLimiter>>(StringComparer.OrdinalIgnoreCase)
{
    ["yeeter"] = _ => new TaskYeeter(),
};

var dispatchers = new Dictionary<string, Func<RunOptions, IDispatcher>>(StringComparer.OrdinalIgnoreCase)
{
    ["dumptruck"] = _ => new Dumptruck(),
    [RunOptions.BatchDispatcherName] = o => new BatchDispatcher(o.BatchSize, TimeSpan.FromMilliseconds(o.BatchDelayMs), o.BatchWait),
};

RunOptions options;
try
{
    options = RunOptions.Parse(args, limiters.Keys, dispatchers.Keys);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine(RunOptions.Usage(limiters.Keys, dispatchers.Keys));
    return 2;
}

if (options.ShowHelp)
{
    Console.WriteLine(RunOptions.Usage(limiters.Keys, dispatchers.Keys));
    return 0;
}

LogHelper.OpenLogFile(options.LogFile);
try
{
    var apiService = new FakeApiService(options.MaxConnections, TimeSpan.FromMilliseconds(options.TimeoutMs));
    var rateLimiter = limiters[options.Limiter](options);
    var dispatcher = dispatchers[options.Dispatcher](options);
    // One slot per request; a slot stays null until the dispatcher submits that request.
    var method1Tasks = new Task<Method1Response>?[options.Count];
    var method2Tasks = new Task<Method2Response>?[options.Count];
    var temperatureCounts = new Dictionary<SystemTemperature, int>();

    // Nothing starts here: each submission only goes to the rate limiter when the dispatcher invokes it.
    var submissions = new List<Func<Submission>>();
    for (var i = 0; i < options.Count; i++)
    {
        var index = i;

        var request1 = new Method1Request();
        submissions.Add(() => Submit(() => apiService.Method1(request1), method1Tasks, index));

        var request2 = new Method2Request();
        submissions.Add(() => Submit(() => apiService.Method2(request2), method2Tasks, index));
    }

    LogHelper.Log($"Limiter: {rateLimiter.GetType().Name}, dispatcher: {dispatcher}");
    LogHelper.Log($"Requests: {options.Count} x 2 methods, max connections: {apiService.MaxNumberConnections}, timeout: {apiService.Timeout.TotalMilliseconds}ms");
    LogHelper.Log($"Request log: {LogHelper.LogFilePath}");
    var stopwatch = Stopwatch.StartNew();

    await dispatcher.DispatchAsync(submissions);

    LogHelper.Log($"All requests submitted after {stopwatch.Elapsed.TotalSeconds:F2}s, waiting for them to finish...");

    var method1Outcome = await TallyOutcomes(method1Tasks, response => response.Result);
    var method2Outcome = await TallyOutcomes(method2Tasks, response => response.Result);
    stopwatch.Stop();

    LogHelper.Log($"Finished in {stopwatch.Elapsed.TotalSeconds:F2}s");
    LogHelper.Log($"Peak concurrent calls: {apiService.PeakConcurrentCalls} / {apiService.MaxNumberConnections}");
    LogHelper.Log($"Temperatures: {string.Join(", ", Enum.GetValues<SystemTemperature>().Select(t => $"{t}={temperatureCounts.GetValueOrDefault(t)}"))}");
    method1Outcome.Print("Method1");
    method2Outcome.Print("Method2");
    return 0;

    // Dispatchers invoke submissions one at a time, so these array/Dictionary updates never run concurrently.
    // Submitting the same request again (a retry) replaces its earlier attempt, so only the last attempt is tallied.
    Submission Submit<TResponse>(Func<Task<TResponse>> taskFactory, Task<TResponse>?[] tasks, int index)
    {
        var result = rateLimiter.ApplyRateLimit(taskFactory);
        tasks[index] = result.Task;
        temperatureCounts[result.Temperature] = temperatureCounts.GetValueOrDefault(result.Temperature) + 1;
        return new Submission(result.Task, result.Temperature);
    }
}
catch (Exception ex)
{
    // Anything that escapes the run itself (e.g. a limiter throwing synchronously) lands here.
    LogHelper.Log($"FATAL: {ex}");
    LogHelper.LogToFile($"FATAL: {ex}");
    return 1;
}
finally
{
    LogHelper.CloseLogFile();
}

// Await each task individually so every exception is observed, not just the first one Task.WhenAll would throw.
static async Task<Outcome> TallyOutcomes<TResponse>(IEnumerable<Task<TResponse>?> tasks, Func<TResponse, ApiResult> getResult)
{
    var outcome = new Outcome();
    foreach (var task in tasks)
    {
        if (task is null)
        {
            outcome.NeverSubmitted++;
            continue;
        }

        try
        {
            var result = getResult(await task);
            outcome.Results[result] = outcome.Results.GetValueOrDefault(result) + 1;
        }
        catch (Exception ex)
        {
            var key = $"{ex.GetType().Name}: {ex.Message}";
            outcome.Exceptions[key] = outcome.Exceptions.GetValueOrDefault(key) + 1;
        }
    }
    return outcome;
}

class Outcome
{
    public Dictionary<ApiResult, int> Results { get; } = new();
    public Dictionary<string, int> Exceptions { get; } = new();
    public int NeverSubmitted { get; set; }

    public void Print(string name)
    {
        var results = Enum.GetValues<ApiResult>().Select(r => $"{r}={Results.GetValueOrDefault(r)}");
        var neverSubmitted = NeverSubmitted > 0 ? $", NEVER SUBMITTED={NeverSubmitted}" : "";
        LogHelper.Log($"{name}: {string.Join(", ", results)}, threw={Exceptions.Values.Sum()}{neverSubmitted}");
        foreach (var (exception, count) in Exceptions.OrderByDescending(e => e.Value))
        {
            LogHelper.Log($"    {count} x {exception}");
        }
    }
}
