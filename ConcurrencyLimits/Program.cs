using System.Diagnostics;
using ConcurrencyLimits;

var limiters = new Dictionary<string, Func<RunOptions, IRateLimiter>>(StringComparer.OrdinalIgnoreCase)
{
    ["yeeter"] = _ => new TaskYeeter(),
    ["skilift"] = _ => new SkiLift(TimeSpan.FromSeconds(1)),
    ["tokenbucket"] = _ => new TokenBucketLimiter(),
    ["waterslide"] = o => new Waterslide(TimeSpan.FromSeconds(1), o.Seats),
    ["waterslide-nowait"] = o => new Waterslide(TimeSpan.Zero, o.Seats),
    ["capped"] = o => GuardedLimiter.PerEndpointCaps(o.Seats),
    ["guarded"] = o => new GuardedLimiter(o.MaxInFlight),
    // Bulkheads are sized from the endpoints' rate limits; the simple scenario's endpoints have none, so it gets none.
    ["guarded-bulkhead"] = o => o.IsFanOut
        ? new GuardedLimiter(o.MaxInFlight, bulkheads: true, FanOutScenario.Profiles[o.Profile].Sum(p => p.RateLimitPerSecond))
        : new GuardedLimiter(o.MaxInFlight),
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
EventLog.Open(options.EventsFile);
try
{
    IScenario scenario = options.IsFanOut
        ? new FanOutScenario(options)
        : new SimpleScenario(options);
    var rateLimiter = limiters[options.Limiter](options);
    var dispatcher = dispatchers[options.Dispatcher](options);
    var temperatureCounts = new Dictionary<SystemTemperature, int>();

    // Cancelled only if the whole run is abandoned; nothing does that yet.
    using var runCancellation = new CancellationTokenSource();

    // Nothing starts here: each submission only goes to the rate limiter when the dispatcher invokes it.
    // Every submission is wrapped so the temperature it reports is counted, whatever the scenario.
    var units = scenario.BuildUnits(rateLimiter, runCancellation.Token)
        .Select(unit => unit with { Submissions = unit.Submissions.Select(CountTemperature).ToList() })
        .ToList();

    LogHelper.Log($"Limiter: {rateLimiter}, dispatcher: {dispatcher}");
    LogHelper.Log(scenario.Description);
    LogHelper.Log($"Request log: {LogHelper.LogFilePath}");
    LogHelper.Log($"Event log: {EventLog.FilePath}");
    EventLog.Write("meta", detail: $"limiter={rateLimiter}");
    EventLog.Write("meta", detail: $"dispatcher={dispatcher}");
    EventLog.Write("meta", detail: $"scenario={scenario.Description}");
    var stopwatch = Stopwatch.StartNew();

    await dispatcher.DispatchAsync(units);

    LogHelper.Log($"All requests submitted after {stopwatch.Elapsed.TotalSeconds:F2}s, waiting for them to finish...");

    await scenario.WaitForCompletionAsync();
    stopwatch.Stop();

    LogHelper.Log($"Finished in {stopwatch.Elapsed.TotalSeconds:F2}s");
    LogHelper.Log($"Temperatures: {string.Join(", ", Enum.GetValues<SystemTemperature>().Select(t => $"{t}={temperatureCounts.GetValueOrDefault(t)}"))}");
    scenario.PrintSummary();
    return 0;

    // Dispatchers invoke submissions one at a time, so this Dictionary update never runs concurrently.
    // A retry counts as another answer, so the total can exceed the number of requests.
    Func<Submission> CountTemperature(Func<Submission> submit) => () =>
    {
        var submission = submit();
        temperatureCounts[submission.Temperature] = temperatureCounts.GetValueOrDefault(submission.Temperature) + 1;
        return submission;
    };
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
    EventLog.Close();
}
