using System.Globalization;

namespace ConcurrencyLimits;

public sealed class RunOptions
{
    public const string BatchDispatcherName = "batch";
    public static readonly IReadOnlyList<string> GuardedLimiterNames = ["guarded", "guarded-bulkhead"];
    public static readonly IReadOnlyList<string> SeatedLimiterNames = ["waterslide", "waterslide-nowait", "capped"];
    public const string SimpleScenarioName = "simple";
    public const string FanOutScenarioName = "fanout";
    public static readonly IReadOnlyList<string> ScenarioNames = [SimpleScenarioName, FanOutScenarioName];

    public bool ShowHelp { get; private set; }
    public string Scenario { get; private set; } = SimpleScenarioName;
    public string Limiter { get; private set; } = "yeeter";
    public string Dispatcher { get; private set; } = "dumptruck";
    private int? _timeoutMs;

    /// <summary>The --timeout-ms value, or the chosen scenario's default if it wasn't given.</summary>
    public int TimeoutMs => _timeoutMs ?? (int)(IsFanOut ? FakeClientHost.DefaultTimeout : FakeApiService.DefaultTimeout).TotalMilliseconds;

    public bool IsFanOut => Scenario.Equals(FanOutScenarioName, StringComparison.OrdinalIgnoreCase);
    public string LogFile { get; private set; } = Path.Combine("logs", $"run-{DateTime.Now:yyyyMMdd-HHmmss}.log");
    private string? _eventsFile;

    /// <summary>The --events-file value, or the log file's path with a <c>.events.csv</c> extension.</summary>
    public string EventsFile => _eventsFile ?? Path.ChangeExtension(LogFile, ".events.csv");

    // --scenario simple
    public int Count { get; private set; } = 1000;
    public int MaxConnections { get; private set; } = FakeApiService.DefaultMaxNumberConnections;

    // --scenario fanout
    public int Elements { get; private set; } = 600;
    public string Profile { get; private set; } = FanOutScenario.DefaultProfileName;
    public int FdLimit { get; private set; } = FakeClientHost.DefaultFdLimit;
    public int FdReserved { get; private set; } = FakeClientHost.DefaultFdReserved;
    public double LatencyScale { get; private set; } = 1.0;
    public double CapacityFactor { get; private set; } = 1.0;
    public TimeSpan MinLatency { get; private set; } = LatencyCurve.DefaultMin;
    public TimeSpan MaxLatency { get; private set; } = LatencyCurve.DefaultMax;

    // --limiter waterslide / waterslide-nowait / capped
    public SeatRule Seats { get; private set; } = SeatRule.Rate;

    // --limiter guarded / guarded-bulkhead
    private int? _maxInFlight;

    /// <summary>
    /// The --max-in-flight value. Defaults to 90% of the free file descriptors (fanout) or the API's connection
    /// limit (simple), leaving a margin for anything else the process opens.
    /// </summary>
    public int MaxInFlight => _maxInFlight ?? (IsFanOut ? (int)((FdLimit - FdReserved) * 0.9) : MaxConnections);

    // --dispatcher batch
    public int BatchSize { get; private set; } = 100;
    public int BatchDelayMs { get; private set; } = 1000;
    public bool BatchWait { get; private set; }

    public static string Usage(IEnumerable<string> limiterNames, IEnumerable<string> dispatcherNames) => $"""
        Usage: dotnet run --project ConcurrencyLimits -- [options]

          --scenario <name>        Workload to run: {string.Join(", ", ScenarioNames)} (default: {SimpleScenarioName})
          --limiter <name>         Rate limiter to use: {string.Join(", ", limiterNames)} (default: yeeter)
          --dispatcher <name>      How requests are submitted: {string.Join(", ", dispatcherNames)} (default: dumptruck)
          --timeout-ms <n>         How long a call waits for a response before timing out
                                   (default: {FakeApiService.DefaultTimeout.TotalMilliseconds} for {SimpleScenarioName}, {FakeClientHost.DefaultTimeout.TotalMilliseconds} for {FanOutScenarioName})
          --log-file <path>        Where to write the per-request log (default: logs/run-<timestamp>.log)
          --events-file <path>     Where to write the CSV of events for plotting (default: the log file's path
                                   with a .events.csv extension)
          -h, --help               Show this help

        Options for --scenario {SimpleScenarioName} (two methods on one API with a connection limit):
          --count <n>              Requests to send per method; total is 2n (default: 1000)
          --max-connections <n>    Connection limit of the fake API (default: {FakeApiService.DefaultMaxNumberConnections})

        Options for --scenario {FanOutScenarioName} (each element makes 30 calls to 10 rate-limited endpoints):
          --elements <n>           Elements to process (default: 600)
          --profile <name>         Endpoints and calls per element: {string.Join(", ", FanOutScenario.Profiles.Keys)} (default: {FanOutScenario.DefaultProfileName})
          --fd-limit <n>           File descriptors the client process may open (default: {FakeClientHost.DefaultFdLimit})
          --fd-reserved <n>        File descriptors already used by the platform (default: {FakeClientHost.DefaultFdReserved})
          --latency-scale <x>      Multiplies every response time, to simulate a slower API (default: 1.0)
          --capacity-factor <x>    Endpoints' real capacity as a fraction of their advertised limit (default: 1.0)
          --latency-ms <min>,<max> Range of normal response times, spread evenly on a log scale
                                   (default: {LatencyCurve.DefaultMin.TotalMilliseconds},{LatencyCurve.DefaultMax.TotalMilliseconds})

        Options for --limiter {string.Join(" / ", GuardedLimiterNames)}:
          --max-in-flight <n>      Most calls in flight at once (default: 90% of the free FDs for {FanOutScenarioName},
                                   the connection limit for {SimpleScenarioName})

        Options for --limiter {string.Join(" / ", SeatedLimiterNames)}:
          --seats <rule>           Calls in flight each endpoint allows: rate (its rate limit per second) or
                                   scaled (its rate limit times its calls per element) (default: rate)

        Options for --dispatcher {BatchDispatcherName}:
          --batch-size <n>         Units per batch: requests ({SimpleScenarioName}) or elements ({FanOutScenarioName}) (default: 100)
          --batch-delay-ms <n>     Delay between batches in milliseconds (default: 1000)
          --batch-wait             Wait for every call in a batch to finish before the delay (default: off)
        """;

    /// <exception cref="ArgumentException">An argument is unknown, missing its value, or invalid.</exception>
    public static RunOptions Parse(string[] args, IReadOnlyCollection<string> limiterNames, IReadOnlyCollection<string> dispatcherNames)
    {
        var options = new RunOptions();
        string? batchOptionUsed = null;
        string? simpleOptionUsed = null;
        string? fanOutOptionUsed = null;
        string? guardedOptionUsed = null;
        string? seatsOptionUsed = null;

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
                case "--scenario":
                    options.Scenario = NextName(ScenarioNames, "scenario");
                    break;
                case "--limiter":
                    options.Limiter = NextName(limiterNames, "limiter");
                    break;
                case "--dispatcher":
                    options.Dispatcher = NextName(dispatcherNames, "dispatcher");
                    break;
                case "--timeout-ms":
                    options._timeoutMs = NextInt(minimum: 1);
                    break;
                case "--log-file":
                    options.LogFile = NextValue();
                    break;
                case "--events-file":
                    options._eventsFile = NextValue();
                    break;
                case "--count":
                    simpleOptionUsed = arg;
                    options.Count = NextInt(minimum: 1);
                    break;
                case "--max-connections":
                    simpleOptionUsed = arg;
                    options.MaxConnections = NextInt(minimum: 1);
                    break;
                case "--elements":
                    fanOutOptionUsed = arg;
                    options.Elements = NextInt(minimum: 1);
                    break;
                case "--profile":
                    fanOutOptionUsed = arg;
                    options.Profile = NextName(FanOutScenario.Profiles.Keys.ToList(), "profile");
                    break;
                case "--fd-limit":
                    fanOutOptionUsed = arg;
                    options.FdLimit = NextInt(minimum: 1);
                    break;
                case "--fd-reserved":
                    fanOutOptionUsed = arg;
                    options.FdReserved = NextInt(minimum: 0);
                    break;
                case "--latency-scale":
                    fanOutOptionUsed = arg;
                    options.LatencyScale = NextPositiveDouble();
                    break;
                case "--capacity-factor":
                    fanOutOptionUsed = arg;
                    options.CapacityFactor = NextPositiveDouble();
                    break;
                case "--latency-ms":
                    fanOutOptionUsed = arg;
                    (options.MinLatency, options.MaxLatency) = NextLatencyRange();
                    break;
                case "--seats":
                    seatsOptionUsed = arg;
                    options.Seats = SeatRules.ByName[NextName(SeatRules.ByName.Keys.ToList(), "seat rule")];
                    break;
                case "--max-in-flight":
                    guardedOptionUsed = arg;
                    options._maxInFlight = NextInt(minimum: 1);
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

        RequireOwner(batchOptionUsed, options.Dispatcher, BatchDispatcherName, "--dispatcher");
        RequireOwner(simpleOptionUsed, options.Scenario, SimpleScenarioName, "--scenario");
        RequireOwner(fanOutOptionUsed, options.Scenario, FanOutScenarioName, "--scenario");
        if (guardedOptionUsed is not null && !GuardedLimiterNames.Contains(options.Limiter, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{guardedOptionUsed}' only applies to '--limiter {string.Join("' or '--limiter ", GuardedLimiterNames)}'.");
        }

        if (seatsOptionUsed is not null && !SeatedLimiterNames.Contains(options.Limiter, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{seatsOptionUsed}' only applies to '--limiter {string.Join("' or '--limiter ", SeatedLimiterNames)}'.");
        }

        if (options.FdReserved >= options.FdLimit)
        {
            throw new ArgumentException($"'--fd-reserved' ({options.FdReserved}) must be less than '--fd-limit' ({options.FdLimit}).");
        }

        return options;

        // An option that only applies to one scenario or dispatcher is rejected if a different one was chosen.
        static void RequireOwner(string? optionUsed, string chosen, string owner, string ownerOption)
        {
            if (optionUsed is not null && !chosen.Equals(owner, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"'{optionUsed}' only applies to '{ownerOption} {owner}'.");
            }
        }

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

        (TimeSpan, TimeSpan) NextLatencyRange()
        {
            var name = args[i];
            var value = NextValue();
            var parts = value.Split(',');
            if (parts.Length == 2
                && int.TryParse(parts[0], out var min) && int.TryParse(parts[1], out var max)
                && min >= 1 && max > min)
            {
                return (TimeSpan.FromMilliseconds(min), TimeSpan.FromMilliseconds(max));
            }
            throw new ArgumentException($"'{name}' must be <min>,<max> in whole milliseconds with 1 <= min < max, got '{value}'.");
        }

        double NextPositiveDouble()
        {
            var name = args[i];
            var value = NextValue();
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                || !double.IsFinite(number) || number <= 0)
            {
                throw new ArgumentException($"'{name}' must be a number > 0, got '{value}'.");
            }
            return number;
        }
    }
}
