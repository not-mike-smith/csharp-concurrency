# ConcurrencyLimits

A command-line test bench for trying out rate-limiting strategies against a fake API with a hard connection limit.

Each run sends a batch of requests to `FakeApiService` and prints what happened: how many succeeded, timed out, or were rejected, and how close the run came to the connection limit. The interesting parts are pluggable, so you can write a new strategy and compare it against the others from the command line:

- **Rate limiter** (`IRateLimiter`): decides whether, and when, each request may start.
- **Dispatcher** (`IDispatcher`): decides the pace at which requests are handed to the rate limiter, as the calling code does in production.

Two built-in "theoretical zero point" implementations do no limiting at all, so there is something to compare against.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- The `System.Threading.RateLimiting` NuGet package, which `dotnet build` restores automatically.

## Building and running

From the repository root:

```bash
dotnet build
dotnet run --project ConcurrencyLimits -- [options]
```

`dotnet build` uses the solution file (`ConcurrencyLimits.slnx`). `dotnet run` can't run a solution, so it needs `--project ConcurrencyLimits`. Everything after `--` is passed to the program instead of to `dotnet`.

For a quick first run that won't overload anything:

```bash
dotnet run --project ConcurrencyLimits -- --count 30
```

Or from inside the `ConcurrencyLimits/` folder you can drop `--project`:

```bash
cd ConcurrencyLimits
dotnet run -- --count 30
```

## Options

| Option | Default | What it does |
|---|---|---|
| `--scenario <name>` | `simple` | Which workload to run: `simple` (described below) or `fanout` (see [The fan-out scenario](#the-fan-out-scenario)). |
| `--limiter <name>` | `yeeter` | Which `IRateLimiter` to use. See [Built-in implementations](#built-in-implementations). |
| `--dispatcher <name>` | `dumptruck` | Which `IDispatcher` to use. |
| `--timeout-ms <n>` | `10000` (simple), `30000` (fanout) | How long a call waits for a response before giving up. A timed-out call returns `ApiResult.Timeout` and frees its connection. The fan-out default is the real process's timeout; it is longer than the slowest normal response, so only calls to a struggling endpoint time out. |
| `--log-file <path>` | `logs/run-<timestamp>.log` | Where to write the per-request log. Relative paths are relative to the directory you run from. |
| `--events-file <path>` | the log file's path with `.events.csv` | Where to write a CSV of events for plotting: one row per call submitted, released, opened, closed or refused an FD, plus endpoint health changes, element outcomes, batches and run settings. Columns: `t_ms,event,endpoint,request,element,value,detail`. Only the fan-out scenario records calls. |
| `-h`, `--help` | | Print the options and the available limiter and dispatcher names. |

These apply only with `--scenario simple` (the default). Passing them with `--scenario fanout` is an error:

| Option | Default | What it does |
|---|---|---|
| `--count <n>` | `1000` | Requests to send **per method**. The fake API has two methods, so a run sends `2n` requests in total. |
| `--max-connections <n>` | `100` | How many calls the fake API can handle at once. Any call beyond that throws `InvalidOperationException: Ran out of connections!` |

These apply only with `--scenario fanout`. Passing them with `--scenario simple` is an error:

| Option | Default | What it does |
|---|---|---|
| `--elements <n>` | `600` | Elements to process. Each one makes 30 calls. |
| `--profile <name>` | `default` | Calls per element: `default` (E1 8, E2 8, E3 7, E4–E10 1 each: 30 calls), `grown` (E1 10, E2 9, E3 9: 35 calls), as if a later code change added calls, or `thirteen` (13 endpoints, all 20/s: E1 16, E2 4, E3–E13 1 each: 31 calls). |
| `--fd-limit <n>` | `1024` | File descriptors the client process may have open (Lambda's limit). Each call in flight uses one. |
| `--fd-reserved <n>` | `100` | File descriptors already used by the platform, so not available for calls. |
| `--latency-scale <x>` | `1.0` | Multiplies every response time, to simulate a slower API. |
| `--latency-ms <min>,<max>` | `10,30000` | The range of normal response times, spread evenly on a log scale. `900,7000` averages 3 s with 5% under 1 s; `20,60` averages about 35 ms. |
| `--capacity-factor <x>` | `1.0` | The endpoints' real capacity as a fraction of their advertised limit. Below 1.0, an endpoint struggles even when its limit is respected. |

This applies only with `--limiter guarded` or `--limiter guarded-bulkhead`:

| Option | Default | What it does |
|---|---|---|
| `--max-in-flight <n>` | 90% of the free FDs (fanout), `--max-connections` (simple) | The most calls in flight at once, across all endpoints. |

This applies only with `--limiter waterslide`, `--limiter waterslide-nowait` or `--limiter capped`:

| Option | Default | What it does |
|---|---|---|
| `--seats <rule>` | `rate` | Calls in flight each endpoint allows: `rate` (its rate limit, e.g. 20 for 20/s) or `scaled` (its rate limit × its calls per element, e.g. 320 for an endpoint called 16 times). |

These apply only with `--dispatcher batch`. Passing them with any other dispatcher is an error:

| Option | Default | What it does |
|---|---|---|
| `--batch-size <n>` | `100` | Units per batch: requests with `--scenario simple`, elements with `--scenario fanout`. |
| `--batch-delay-ms <n>` | `1000` | Delay between batches, in milliseconds. `0` is allowed. |
| `--batch-wait` | off | Wait for every call in a batch to finish before the delay. Without it, a new batch starts after the delay even if earlier calls are still running. |

### Examples

```bash
# Baseline: everything at once, no limiting. Most requests fail.
dotnet run --project ConcurrencyLimits --

# Batches of 100, one second apart, not waiting for each batch to finish.
dotnet run --project ConcurrencyLimits -- --dispatcher batch

# Batches of 50 that each finish before the next starts. Nothing fails, but it's slow.
dotnet run --project ConcurrencyLimits -- --dispatcher batch --count 100 --batch-size 50 --batch-delay-ms 500 --batch-wait

# A tighter API: 20 connections and a 2 second timeout.
dotnet run --project ConcurrencyLimits -- --max-connections 20 --timeout-ms 2000 --count 100
```

## Reading the output

The console shows a summary:

```
Limiter: TaskYeeter, dispatcher: Dumptruck
Requests: 1000 x 2 methods, max connections: 100, timeout: 10000ms
Request log: /path/to/logs/run-20261008-142000.log
All requests submitted after 0.05s, waiting for them to finish...
Finished in 10.04s
Temperatures: Cool=2000, Warm=0, Hot=0
Peak concurrent calls: 100 / 100
Method1: Ok=50, Timeout=8, Over400=0, ServerError=0, threw=942
    942 x InvalidOperationException: Ran out of connections!
Method2: Ok=49, Timeout=8, Over400=0, ServerError=0, threw=943
    943 x InvalidOperationException: Ran out of connections!
```

- **All requests submitted after**: how long the dispatcher took to hand everything to the rate limiter.
- **Finished in**: total time until every request has completed.
- **Peak concurrent calls**: the most calls the fake API had running at once. Reaching the maximum means requests were probably being rejected.
- **Temperatures**: how many times the rate limiter answered Cool, Warm or Hot. A retry counts as another answer, so this total can be larger than the number of requests.
- **Ok / Timeout / Over400 / ServerError**: the `ApiResult` of each request that reached the API. Each request is counted once, by its last attempt. `FakeApiService` never returns `ServerError`; it is for endpoints that fail under load.
- **threw**: requests whose task failed with an exception, grouped by exception type and message underneath. "Ran out of connections" means the API's limit was exceeded. A rate limiter that rejects requests itself shows up here too, as its own exception type.
- **NEVER SUBMITTED**: only shown if a dispatcher returned without submitting every request, which is a bug in the dispatcher.

The log file has one line for every request sent and every response received, plus batch start and finish lines from the batch dispatcher. Use it to see exactly what happened when. Log files go in `logs/`, which git ignores.

## How the fake API behaves

`FakeApiService` (in `FakeTask.cs`) stands in for the real API:

- **Connection limit.** If all `--max-connections` connections are busy, a call throws immediately instead of waiting. The rate limiter's job is to keep this from happening.
- **Response times.** Each call takes a random time from 10 ms to 30 s, drawn so that short calls are far more common than long ones: half take under about 0.5 s, but there is a long tail.
- **Timeouts.** With the default 10 s timeout, about 14% of calls time out. With 20 s, about 5% do.
- **Errors.** About 0.4% of calls return `ApiResult.Over400`. Whether a call fails depends on its request ID, not on load.

As a rough guide, with the defaults the API can sustain about 35–40 requests per second: 100 connections ÷ about 2.6 s average call time (the timeout cuts off the long tail). Anything that starts requests faster than that for long will run out of connections.

## The fan-out scenario

`--scenario fanout` (in `FanOutScenario.cs`) simulates a process that calls 10 vendor endpoints for every element it processes:

| Endpoints | Calls per element | Advertised limit |
|---|---|---|
| E1, E2 | 8 each | 60/s |
| E3 | 7 | 60/s |
| E4–E10 | 1 each | 10/s |

That's 30 calls per element. Each element is one unit, so `--dispatcher batch --batch-size 60` submits 60 elements (1,800 calls) per batch.

**The client** (`FakeClientHost`) has `--fd-limit` file descriptors, of which `--fd-reserved` are already in use. Every call in flight holds one. A call that can't get one fails immediately with `SocketException: Too many open files`, as .NET does on Linux.

**The endpoints** (`FakeEndpoint`) never answer 429. Past their capacity (`--capacity-factor` × the advertised limit) they degrade:

- **Strained** while it gets more than 10% over capacity within a second: slower and some 5xx, up to 3× latency and 10% 5xx.
- **Down** once it gets more than 20% over capacity across 5 s: calls hang until the client times out. It recovers 15 s after that last happened.

These thresholds assume the vendor's advertised limits include a safety factor, so a few calls of timing jitter don't hurt. The compliance check in the summary is still strict: one call over the advertised limit counts as a violation.

Response times otherwise follow the same curve as the simple scenario, multiplied by `--latency-scale`. The default timeout is 30 s, the real process's value, so a healthy call never times out (the curve tops out at 30 s). That matters because there are no retries: with a 10 s timeout about 14% of calls time out, and only about 1% of elements would succeed.

**No retries.** An element fails as soon as any of its calls doesn't return `Ok`. Its cancellation token is then cancelled, so a limiter that honours the token can drop the element's calls that it hasn't released yet.

The summary adds:

- **Peak FDs in use**, including the reserved ones.
- **Elements** complete and failed, and complete elements per second, the throughput that matters.
- **Calls**: how many the limiter released, how many reached the vendor, how many the limiter dropped after cancellation, and how many were cancelled after release. **Wasted calls** went to the vendor after their element had already failed.
- **A traffic table per endpoint**: calls that arrived, the most in any 1 s and any 5 s, how long calls waited in the limiter, and how long the endpoint spent Healthy, Strained and Down.
- **A results table per endpoint**, like the simple scenario's.
- **Vendor limits: RESPECTED or VIOLATED.** The vendor's rule, as we understand it, is no more than 5 s worth of requests in any 5 s. Any endpoint over it fails the run, whether or not it went down.

## The fan-out experiments

For a write-up of these results for readers new to the project, with figures, see [docs/fanout-results.md](docs/fanout-results.md).

`./experiments.sh` runs 13 named experiments, one after another (about 75 minutes), or just the ones you name: `./experiments.sh A B T2`. Each writes `logs/experiments/<run>.txt` (the summary), `.log` and `.events.csv`. All use 600 elements, the real process's 30 s timeout, and 1,024 FDs with 100 reserved. The **degraded vendor** has 70% of its advertised capacity, so a client sending at the advertised limit takes it down. `./experiments.sh --parallel waterslide` runs a separate set of eight, comparing the waterslide with token buckets on a 13-endpoint profile (about 12 minutes); see [the waterslide comparison](docs/waterslide-results.md).

| Run | Limiter | Batching | Vendor | Peak FDs | Calls refused an FD | Elements complete | Complete elements/s | Busiest 5 s ÷ limit |
|---|---|---|---|---|---|---|---|---|
| **A** | ski-lift | 60, waiting | healthy | 764 | 0 | 535 | 1.45 | 1.03 |
| **B** | ski-lift | 60, waiting | degraded | **1,024** | **1,166** | 54 | 0.14 | 1.02 |
| **A2** | ski-lift | none | healthy | **1,024** | **1,762** | 253 | 2.32 | 1.02 |
| B8 | ski-lift | 60, waiting | 80% capacity | **1,024** | **15** | 142 | 0.37 | 1.02 |
| C | ski-lift | 30, waiting | degraded | 581 | 0 | 109 | 0.16 | 0.80 |
| D | ski-lift | 30, waiting, 35 calls/element | degraded | 609 | 0 | 81 | 0.12 | 1.00 |
| **T2** | token buckets | none | degraded | **1,024** | **1,757** | 6 | 0.07 | 0.92 |
| T | token buckets | 60, waiting | degraded | 825 | 0 | 59 | 0.16 | 0.92 |
| **E** | guarded | 60, waiting | healthy | 591 | 0 | 532 | 1.46 | 0.94 |
| **F** | guarded | none | healthy | 871 | 0 | 532 | **4.67** | 0.92 |
| **E7** | guarded | 60, waiting | degraded | 803 | 0 | 54 | 0.15 | 0.92 |
| **F7** | guarded | none | degraded | 931 | 0 | 80 | 0.26 | 0.94 |
| F7B | guarded + bulkheads | none | degraded | 928 | 0 | 12 | 0.04 | 0.93 |

The calls' latencies are random, so exact numbers change from run to run; the pattern doesn't.

### What the runs show

**The ski-lift fails in two ways.**

- **It doesn't track connections.** It limits how many calls *start* each second, but the number *open* is that rate times how long calls take. Without batching (A2) that runs out of FDs even with a healthy vendor. Against a degraded vendor (B), calls hang for the full 30 s timeout and the process runs out at every batch. This reproduces the failure seen during integration testing, which also happened with batching on: it doesn't fail at once, only seconds into each batch, once the busy endpoints go down.
- **It adds a second to every call and can't be cancelled.** Calls queued for an element that has already failed are still sent.

**Batch size only protects by accident.** With a healthy vendor, batches of 60 that each finish before the next keep the ski-lift's FDs in check (A). That holds only while the vendor has the capacity it advertises: a vendor at 80% capacity tips it over (B8). Smaller batches (C, D) keep FDs low, but they work by limiting throughput, and adding calls per element (D) takes the vendor down again.

**Rate limiting alone isn't enough.** Token buckets stay within the vendor's limits and drop queued calls when their element fails. Without batching, against the degraded vendor (T2), they still run out of FDs.

**Capping calls in flight is enough to protect the process.** The guarded limiter never ran out of FDs in any run, including no batching against the degraded vendor (F7, which peaked at exactly its cap plus the reserved FDs: 831 + 100 = 931). It also stays within the vendor's limits in every run. With the cap in place, batching is no longer needed for safety, and without it (F) the process finishes **3.2× faster than the ski-lift with batches of 60 (A)**: 4.67 complete elements per second against 1.45, at a peak of 871 FDs.

### What it doesn't fix

- **A vendor whose real capacity is below what it advertises still fails elements.** With no retries, any call to a Down endpoint fails its element. The guarded limiter keeps the process alive (E7, F7), but completes about as few elements as the ski-lift (B). Only sending below the vendor's real capacity helps, which means either knowing it or adapting to it, for example by backing off when latency or timeouts rise.
- **Bulkheads didn't help here** (F7B), because every endpoint was degraded. They matter when only some endpoints struggle.
- **The simulation doesn't model what running out of FDs does to the rest of the process.** In a real Lambda it also breaks anything else that opens a file or socket, so the guarded runs' advantage in B's conditions is larger than these numbers show.

## Plotting runs

`plots/plot_runs.py` draws figures from the event CSVs that fan-out runs write (see `--events-file`). It needs Python 3 and matplotlib; set it up once from the repository root:

```bash
python3 -m venv .venv
.venv/bin/pip install -r plots/requirements.txt
```

Then, after `./experiments.sh`:

```bash
# One column per run: FDs in use, calls per second arriving at an endpoint, every endpoint's health,
# and elements completed and failed over time.
.venv/bin/python plots/plot_runs.py timeline A B T2

# One bar per run for the headline numbers: complete elements/s, peak FDs, calls refused an FD,
# and the worst endpoint's busiest 5 s against its limit.
.venv/bin/python plots/plot_runs.py summary A B A2 T2 E F E7 F7
```

Run names are looked up in `logs/experiments/`; a path to any `.events.csv` works too. Figures are written to `logs/experiments/plots/` unless you pass `--out`. `--endpoint E4` changes which endpoint the timeline's arrivals panel shows, and `--rate-max 340` raises the top of that panel. `--limit-window 1` makes the summary's limit check use the busiest second instead of the busiest 5 s. `--shared-time` gives every timeline column the same time axis, so run lengths compare directly. `plots/seat_diagram.py` draws the schematic in the waterslide write-up.

## How a run fits together

```
IScenario.BuildUnits ──builds──▶ list of work units, each holding submissions (nothing started yet)
     │
     ▼
IDispatcher.DispatchAsync      decides when each submission is invoked
     │  invokes a submission
     ▼
IRateLimiter.ApplyRateLimit    decides whether/when the API call actually starts
     │  invokes the task factory
     ▼
FakeApiService.Method1/Method2
```

A **scenario** (`IScenario`) is the workload: which requests are made, to which fake API, and how the results are summarised. `SimpleScenario` is the one described in this README: `--count` requests to each of `Method1` and `Method2`.

A **submission** is a `Func<Submission>`. Invoking it passes one request to the rate limiter and returns a `Submission`, which contains the endpoint the request was for, the request's `Task` and the `SystemTemperature` the limiter reported. Nothing reaches the rate limiter until the dispatcher invokes the submission.

A **work unit** (`WorkUnit`) groups submissions that belong together, such as all the calls needed to process one element. In `SimpleScenario` each unit holds a single request.

## Built-in implementations

| Name | Kind | What it does |
|---|---|---|
| `yeeter` | rate limiter (`TaskYeeter`) | Starts every request immediately and always reports Cool. A zero point: no limiting at all. |
| `skilift` | rate limiter (`SkiLift`) | The rate limiter from the refactor that failed integration testing. Per endpoint, a `SemaphoreSlim` with one "chair" per request its limit allows per second. A request takes a chair, waits 1 s, frees the chair, and only then starts its call. Never over the limit in any second, but every call waits at least 1 s, calls in flight aren't tracked, and cancellation is ignored. Endpoints without a limit skip it. |
| `tokenbucket` | rate limiter (`TokenBucketLimiter`) | A queueing `TokenBucketRateLimiter` per endpoint (from `System.Threading.RateLimiting`), with a burst of a tenth of the limit and a refill rate of the limit minus the burst, so never over the limit in any second. Drops queued requests when their token is cancelled. Doesn't track calls in flight. Reports Warm when a request had to queue. |
| `guarded` | rate limiter (`GuardedLimiter`) | The proposed replacement for the ski-lift. A `ConcurrencyLimiter` caps calls in flight across all endpoints (`--max-in-flight`, default 90% of the free FDs), held until each call finishes; then each endpoint's token bucket, as in `tokenbucket`. The slot is taken before the token, so freed slots can't release a burst past the vendor's limit. Every wait honours cancellation. Reports Warm when requests are queued or under 20% of slots are free. |
| `waterslide` | rate limiter (`Waterslide`) | The ski-lift, except that a seat is freed only when the call it started finishes. Per endpoint, `--seats` seats; a request takes one, waits 1 s, sends its call, and frees the seat when the call ends. Calls in flight never exceed the seats, and with seats equal to the limit, never over the limit in any second. Cancellation is ignored. |
| `waterslide-nowait` | rate limiter (`Waterslide`) | `waterslide` without the 1 s wait: a pure cap on calls in flight per endpoint, so the rate is seats ÷ response time. |
| `capped` | rate limiter (`GuardedLimiter`) | A `ConcurrencyLimiter` per endpoint, sized by `--seats`, then that endpoint's token bucket, as in `tokenbucket`. No cap across endpoints: calls in flight are bounded by the sum of the caps. Every wait honours cancellation. |
| `guarded-bulkhead` | rate limiter (`GuardedLimiter`) | `guarded` plus a `ConcurrencyLimiter` per endpoint holding its share of the cap, in proportion to its rate limit, so one struggling endpoint can't hold every slot. |
| `dumptruck` | dispatcher (`Dumptruck`) | Submits every request immediately, in one tight loop. A zero point: no pacing at all. |
| `batch` | dispatcher (`BatchDispatcher`) | Submits fixed-size batches with a delay between them, like code that saves to the DB periodically. Ignores the temperature. |

## Adding a rate limiter

### The contract

```csharp
public interface IRateLimiter
{
    RateLimitingResult<TResult> ApplyRateLimit<TResult>(
        EndpointProfile endpoint,
        Func<CancellationToken, Task<TResult>> taskFactory,
        CancellationToken cancellationToken);
}
```

You receive a **factory**, not a running task. Invoking `taskFactory(cancellationToken)` is what starts the API call, so your limiter controls whether and when that happens. You also receive:

- `endpoint`: which endpoint the request is for, so you can keep separate limits per endpoint.
- `cancellationToken`: cancelled when the request is no longer wanted. If your limiter is still holding the request (for example, queueing it), drop it without invoking the factory: return a cancelled task, for example by letting `OperationCanceledException` escape an `async` method.

You return:

- `Task`: the task the caller will wait on for the response.
- `Temperature`: how loaded you think the system is. See [What the temperatures mean](#what-the-temperatures-mean).

Rules to follow:

- **Return quickly; never block.** `ApplyRateLimit` is synchronous and dispatchers call it in a loop, so blocking (for example `Thread.Sleep` or `.Wait()`) stalls the whole run. To delay a request, return a `Task` that starts the call later, for example an `async` method that awaits something before calling `taskFactory(cancellationToken)`.
- **`ApplyRateLimit` is called one request at a time**, never concurrently. But the tasks you return complete on thread-pool threads, so any state that is changed when a call finishes (such as an in-flight counter) must be thread-safe: use `Interlocked`, `lock`, or `SemaphoreSlim`.
- **To reject a request**, don't invoke the factory. Return a task that has already failed, using a dedicated exception type so it is counted separately from the API's own errors, and report `Hot`.

### Example

This limiter rejects new requests once `maxInFlight` are running, and reports Warm above 80% of that:

```csharp
namespace ConcurrencyLimits;

// RateLimitRejectedException is defined in TokenBucketLimiter.cs; reuse it for rejected requests.

public class Gatekeeper(int maxInFlight) : IRateLimiter
{
    private int _inFlight;

    public RateLimitingResult<TResult> ApplyRateLimit<TResult>(
        EndpointProfile endpoint,
        Func<CancellationToken, Task<TResult>> taskFactory,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _inFlight) >= maxInFlight)
        {
            // Hot: the factory is never invoked, so nothing reaches the API.
            return new RateLimitingResult<TResult>
            {
                Task = Task.FromException<TResult>(new RateLimitRejectedException()),
                Temperature = SystemTemperature.Hot,
            };
        }

        var inFlight = Interlocked.Increment(ref _inFlight);
        return new RateLimitingResult<TResult>
        {
            Task = RunThenRelease(taskFactory, cancellationToken),
            Temperature = inFlight >= maxInFlight * 0.8 ? SystemTemperature.Warm : SystemTemperature.Cool,
        };
    }

    private async Task<TResult> RunThenRelease<TResult>(
        Func<CancellationToken, Task<TResult>> taskFactory, CancellationToken cancellationToken)
    {
        try
        {
            return await taskFactory(cancellationToken);
        }
        finally
        {
            // Runs on a thread-pool thread when the call finishes, hence Interlocked.
            Interlocked.Decrement(ref _inFlight);
        }
    }
}
```

### Making it available on the command line

1. Add your class in a new file in `ConcurrencyLimits/`, in the `ConcurrencyLimits` namespace.
2. Register it in the `limiters` dictionary at the top of `Program.cs`. The key is the name used with `--limiter` (case-insensitive). The value is a function that receives the parsed `RunOptions` and creates your limiter:

   ```csharp
   var limiters = new Dictionary<string, Func<RunOptions, IRateLimiter>>(StringComparer.OrdinalIgnoreCase)
   {
       ["yeeter"] = _ => new TaskYeeter(),
       ["gatekeeper"] = o => new Gatekeeper(o.MaxConnections),
   };
   ```

3. Run it: `dotnet run --project ConcurrencyLimits -- --limiter gatekeeper`

The new name also appears in `--help` automatically.

Passing `o.MaxConnections` in, as above, means the limiter knows the API's exact limit. That's convenient for experiments, but the real API won't tell you its limit, so a limiter that has to work it out from failures is a more realistic test.

## Adding a dispatcher

### The contract

```csharp
public interface IDispatcher
{
    Task DispatchAsync(IReadOnlyList<WorkUnit> units);
}

public sealed record WorkUnit(int Index, IReadOnlyList<Func<Submission>> Submissions);

public readonly record struct Submission(EndpointProfile Endpoint, Task Task, SystemTemperature Temperature);
```

Your dispatcher must invoke every submission of every unit. Rules to follow:

- **One at a time, never concurrently.** This mirrors production, where the calling code shares an EF `DbContext` that breaks if used from more than one thread. Awaiting between submissions is fine; starting several submissions in parallel (for example with `Parallel.ForEach` or `Task.Run`) is not.
- **Return once everything has been submitted.** You don't have to wait for the calls to finish; `Program.cs` waits for them afterwards.
- **Retrying is allowed.** Invoking the same submission again sends that request through the rate limiter again. Only the last attempt counts in the results, so retrying a rejected request doesn't double-count it.
- **To wait for submitted calls**, await their `Task`s. These tasks can fail, so if you only want to know that they've finished, use `await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing)`, as `BatchDispatcher` does. Failures are still counted in the summary.

### Example

This dispatcher pauses after a Warm answer, and waits and retries after a Hot one:

```csharp
namespace ConcurrencyLimits;

public class Polite(TimeSpan pause) : IDispatcher
{
    public async Task DispatchAsync(IReadOnlyList<WorkUnit> units)
    {
        foreach (var submit in units.SelectMany(unit => unit.Submissions))
        {
            var submission = submit();
            while (submission.Temperature == SystemTemperature.Hot)
            {
                await Task.Delay(pause);
                submission = submit(); // Retry; this attempt replaces the rejected one in the results.
            }

            if (submission.Temperature == SystemTemperature.Warm)
            {
                await Task.Delay(pause);
            }
        }
    }

    // Shown in the run's header line, so include any settings worth seeing there.
    public override string ToString() => $"Polite(pause={pause.TotalMilliseconds}ms)";
}
```

### Making it available on the command line

Register it in the `dispatchers` dictionary at the top of `Program.cs`, the same way as a limiter:

```csharp
var dispatchers = new Dictionary<string, Func<RunOptions, IDispatcher>>(StringComparer.OrdinalIgnoreCase)
{
    ["dumptruck"] = _ => new Dumptruck(),
    [RunOptions.BatchDispatcherName] = o => new BatchDispatcher(o.BatchSize, TimeSpan.FromMilliseconds(o.BatchDelayMs), o.BatchWait),
    ["polite"] = _ => new Polite(TimeSpan.FromMilliseconds(100)),
};
```

Then run it: `dotnet run --project ConcurrencyLimits -- --limiter gatekeeper --dispatcher polite`

## What the temperatures mean

`SystemTemperature` is how a rate limiter tells the caller how loaded things are. The team hasn't settled on exact rules yet, but the examples above use this convention:

| Temperature | Was the request started? | What the caller should do |
|---|---|---|
| `Cool` | Yes | Carry on. |
| `Warm` | Yes | Slow down before submitting more. |
| `Hot` | No: the limiter rejected it and the task has already failed | Wait, then retry the same submission. |

An alternative to rejecting is for a limiter to **queue** requests: return a task that waits for a free slot before calling the factory. That pushes back on the caller without needing Hot at all. Comparing the two approaches is a good experiment.

## Adding a command-line option

If your implementation needs its own setting:

1. In `ConcurrencyLimits/RunOptions.cs`, add a property with its default value, for example `public int PauseMs { get; private set; } = 100;`
2. Add a `case` for it in `Parse`. Use `NextInt(minimum: ...)` for numbers and `NextValue()` for strings.
3. Add a line describing it to `Usage`.
4. Use it when registering your implementation in `Program.cs`, for example `o => new Polite(TimeSpan.FromMilliseconds(o.PauseMs))`.

To make an option valid only with your implementation, follow the pattern the `--batch-*` options use: `Parse` records when one was used and rejects it if a different dispatcher was chosen.

## Project layout

| File | Contents |
|---|---|
| `ConcurrencyLimits/Program.cs` | Entry point: registers the limiters and dispatchers, runs the scenario and prints the summary. |
| `ConcurrencyLimits/IScenario.cs` | The scenario interface. |
| `ConcurrencyLimits/SimpleScenario.cs` | The two-method workload described in this README. |
| `ConcurrencyLimits/FanOutScenario.cs` | The fan-out workload: 30 calls per element to 10 rate-limited endpoints. |
| `ConcurrencyLimits/Outcome.cs` | Tallies and prints the results for one endpoint. |
| `ConcurrencyLimits/EndpointProfile.cs` | The endpoint a request is for: its name, advertised rate limit, real capacity and calls per element. |
| `ConcurrencyLimits/RunOptions.cs` | Command-line parsing and help text. |
| `ConcurrencyLimits/IRateLimiter.cs` | The rate limiter interface. |
| `ConcurrencyLimits/TaskYeeter.cs` | The no-op rate limiter. |
| `ConcurrencyLimits/SkiLift.cs` | The per-endpoint "ski-lift" rate limiter from the refactor that failed integration testing. |
| `ConcurrencyLimits/TokenBucketLimiter.cs` | Token buckets per endpoint, and `RateLimitRejectedException`. |
| `ConcurrencyLimits/GuardedLimiter.cs` | The in-flight cap + token buckets (+ optional bulkheads) replacement, and the per-endpoint-caps variant. |
| `ConcurrencyLimits/Waterslide.cs` | The "waterslide" rate limiter, and the `--seats` rules. |
| `ConcurrencyLimits/Dispatchers.cs` | The dispatcher interface, `Submission`, `WorkUnit`, `Dumptruck` and `BatchDispatcher`. |
| `ConcurrencyLimits/FakeTask.cs` | `FakeApiService`, the request and response types, and the `SystemTemperature`, `ApiResult` and `RateLimitingResult` types. |
| `ConcurrencyLimits/LatencyCurve.cs` | The fake APIs' normal response times, described in [How the fake API behaves](#how-the-fake-api-behaves). |
| `ConcurrencyLimits/FakeEndpoint.cs` | One endpoint of a fake vendor API that degrades under load instead of answering 429, and records every arrival. |
| `ConcurrencyLimits/EndpointHealth.cs` | `IEndpointHealthModel`, which decides how an endpoint behaves under load, and its supporting types. |
| `ConcurrencyLimits/DegradingHealthModel.cs` | The health model: Strained (slower, some 5xx) while more than 10% over capacity within a second; Down (calls hang until the client times out) once more than 20% over across 5 s, until 15 s pass without that. |
| `ConcurrencyLimits/FakeClientHost.cs` | The calling machine (a Lambda): every open call holds a file descriptor, and running out throws `SocketException`. |
| `ConcurrencyLimits/LogHelper.cs` | Console and log-file output. |
| `ConcurrencyLimits/EventLog.cs` | The CSV of events for plotting. |
| `experiments.sh` | Runs the named fan-out experiments. |
| `plots/plot_runs.py` | Timeline and summary figures from runs' event CSVs. |
| `plots/seat_diagram.py` | The schematic of how the waterslide and token buckets use their seats. |
| `docs/` | Write-ups of the experiment results, with their figures. |
