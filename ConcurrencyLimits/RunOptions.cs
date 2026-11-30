namespace ConcurrencyLimits;

public sealed class RunOptions
{
    public const string BatchDispatcherName = "batch";

    public bool ShowHelp { get; private set; }
    public string Limiter { get; private set; } = "yeeter";
    public string Dispatcher { get; private set; } = "dumptruck";
    public int Count { get; private set; } = 1000;
    public int BatchSize { get; private set; } = 100;
    public int BatchDelayMs { get; private set; } = 1000;
    public bool BatchWait { get; private set; }
    public int MaxConnections { get; private set; } = FakeApiService.DefaultMaxNumberConnections;
    public int TimeoutMs { get; private set; } = (int)FakeApiService.DefaultTimeout.TotalMilliseconds;
    public string LogFile { get; private set; } = Path.Combine("logs", $"run-{DateTime.Now:yyyyMMdd-HHmmss}.log");

    public static string Usage(IEnumerable<string> limiterNames, IEnumerable<string> dispatcherNames) => $"""
        Usage: dotnet run --project ConcurrencyLimits -- [options]

          --limiter <name>         Rate limiter to use: {string.Join(", ", limiterNames)} (default: yeeter)
          --dispatcher <name>      How requests are submitted: {string.Join(", ", dispatcherNames)} (default: dumptruck)
          --count <n>              Requests to send per method; total is 2n (default: 1000)
          --max-connections <n>    Connection limit of the fake API (default: {FakeApiService.DefaultMaxNumberConnections})
          --timeout-ms <n>         How long a call waits for a response before timing out (default: {FakeApiService.DefaultTimeout.TotalMilliseconds})
          --log-file <path>        Where to write the per-request log (default: logs/run-<timestamp>.log)
          -h, --help               Show this help

        Options for --dispatcher {BatchDispatcherName}:
          --batch-size <n>         Units per batch; each request is one unit (default: 100)
          --batch-delay-ms <n>     Delay between batches in milliseconds (default: 1000)
          --batch-wait             Wait for every call in a batch to finish before the delay (default: off)
        """;

    /// <exception cref="ArgumentException">An argument is unknown, missing its value, or invalid.</exception>
    public static RunOptions Parse(string[] args, IReadOnlyCollection<string> limiterNames, IReadOnlyCollection<string> dispatcherNames)
    {
        var options = new RunOptions();
        string? batchOptionUsed = null;

        // Declared outside the loop so NextValue() can advance past an option's value.
        int i;
        for (i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "-h":
                case "--help":
                    options.ShowHelp = true;
                    break;
                case "--limiter":
                    options.Limiter = NextName(limiterNames, "limiter");
                    break;
                case "--dispatcher":
                    options.Dispatcher = NextName(dispatcherNames, "dispatcher");
                    break;
                case "--count":
                    options.Count = NextInt(minimum: 1);
                    break;
                case "--max-connections":
                    options.MaxConnections = NextInt(minimum: 1);
                    break;
                case "--timeout-ms":
                    options.TimeoutMs = NextInt(minimum: 1);
                    break;
                case "--log-file":
                    options.LogFile = NextValue();
                    break;
                case "--batch-size":
                    batchOptionUsed = arg;
                    options.BatchSize = NextInt(minimum: 1);
                    break;
                case "--batch-delay-ms":
                    batchOptionUsed = arg;
                    options.BatchDelayMs = NextInt(minimum: 0);
                    break;
                case "--batch-wait":
                    batchOptionUsed = arg;
                    options.BatchWait = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{arg}'.");
            }
        }

        if (batchOptionUsed is not null && !options.Dispatcher.Equals(BatchDispatcherName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{batchOptionUsed}' only applies to '--dispatcher {BatchDispatcherName}'.");
        }

        return options;

        string NextValue()
        {
            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"Missing value for '{args[i]}'.");
            }
            return args[++i];
        }

        string NextName(IReadOnlyCollection<string> validNames, string kind)
        {
            var name = NextValue();
            if (!validNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Unknown {kind} '{name}'.");
            }
            return name;
        }

        int NextInt(int minimum)
        {
            var name = args[i];
            var value = NextValue();
            if (!int.TryParse(value, out var number) || number < minimum)
            {
                throw new ArgumentException($"'{name}' must be an integer >= {minimum}, got '{value}'.");
            }
            return number;
        }
    }
}
