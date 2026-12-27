# Fan-out rate limiting: simulation results

During integration testing of a refactor, the Lambda that processes elements by calling 10 vendor endpoints failed in the test environment: it ran out of available network connections, even though elements were processed in batches. This repository simulates that process to compare the refactor's rate limiter with alternatives.

**In short:**

- The simulation reproduces the failure seen during integration testing, with the refactor's per-endpoint ski-lift limiter and batches of 60, when the vendor has less capacity than it advertises.
- Replacing the ski-lift with a better rate limiter (token buckets) doesn't prevent that failure.
- Capping the number of calls in flight does. It prevented the failure in every condition tested, and without batching it processed elements 3.2 times faster than the ski-lift with batches of 60.

These are simulated results. How the vendor behaves under load, and how long calls take, are our assumptions, described below.

## How the simulation works

### The work

Each element makes 30 calls to 10 vendor endpoints:

| Endpoints | Calls per element | Vendor's rate limit |
|---|---|---|
| E1, E2 | 8 each | 60/s |
| E3 | 7 | 60/s |
| E4–E10 | 1 each | 10/s |

Every run processes 600 elements. There are no retries: an element fails on its first call that doesn't succeed, as in the real process.

### The Lambda

Every network connection a Lambda opens uses a **file descriptor**, and Linux allows each Lambda 1,024 of them. The simulation assumes about 100 are already used by the runtime and AWS, leaving 924 for calls. Each call holds one from the moment it's sent until its response arrives or it times out (30 s). When none are left, the next call fails immediately with `SocketException: Too many open files`. **This is the failure seen during integration testing.**

### The vendor (our assumptions)

- **Response times** are random between 10 ms and 30 s: half take under about 0.5 s, but a few take much longer.
- **It never answers "429 Too Many Requests".** When we have overloaded the vendor's test server before, it didn't return any, so the simulated vendor degrades instead:
  - **Strained** when it gets more than 10% over its real capacity within a second: calls slow down (up to 3×) and some return 5xx errors.
  - **Down** when it gets more than 20% over across 5 seconds: calls hang until the client gives up after 30 s. It recovers 15 s after the overload stops.
- **Healthy vendor:** its real capacity matches its advertised limits.
- **Degraded vendor:** its real capacity is 70% of its advertised limits. A client that sends at the advertised limit then overloads it.


### The limiters compared

- **Per-endpoint ski-lift:** the rate limiter in the refactor that failed integration testing. Per endpoint, a `SemaphoreSlim` with one seat per call the limit allows each second. A call takes a seat, waits 1 s, frees the seat, and only then is sent. It doesn't track how many calls are still open, and queued calls can't be cancelled.
- **Token buckets:** a `TokenBucketRateLimiter` per endpoint from `System.Threading.RateLimiting`, set to stay 10% under each limit. Queued calls are dropped when their element has already failed. It doesn't track open calls either.
- **Guarded:** a `ConcurrencyLimiter` that caps calls in flight across all endpoints at 831 (90% of the 924 free file descriptors), held until each call finishes, followed by the same token buckets.

## The simulation reproduces the failure seen during integration testing

With the per-endpoint ski-lift and batches of 60 that each finish before the next starts (run **B**), the simulation fails against the degraded vendor. A few seconds into each batch the busiest endpoints are strained and then go down. Calls to them hang for the full 30 s, the Lambda runs out of file descriptors, and 1,166 calls are refused, including calls to endpoints that were still healthy.

Against a healthy vendor, the same setup (run **A**) gets by, peaking at 764 file descriptors. So in the simulation, batches of 60 fail only when the vendor is slower or has less capacity than advertised. That's consistent with the failure in testing, which happened with batching on. The test logs would show whether calls to the vendor slowed down before it.

With the guarded limiter under the same conditions (run **E7**), the Lambda peaks at 803 file descriptors and never refuses a call. The degraded vendor still goes down, so elements still fail.

![Timelines for B (ski-lift) and E7 (guarded), batches of 60, degraded vendor. B's file descriptors reach the 1,024 limit at every batch and 1,166 calls are refused; E7 peaks at 803 and refuses none.](fanout-results/failure-B-vs-E7.png)

*Panels, top to bottom: file descriptors in use; calls per second arriving at E1; each endpoint's health (green healthy, amber strained, red down); elements completed and failed.*

## A better rate limiter alone doesn't prevent it

Token buckets fix some of the ski-lift's limitations: they add no fixed 1 s delay, and they drop queued calls for elements that have already failed. Without batching, against the degraded vendor (run **T2**), they still ran out of file descriptors, with 1,757 calls refused.

The reason applies to any rate limiter. It controls how many calls *start* each second, but the number *open at once* is that rate multiplied by how long calls take. When the vendor slows down, calls take up to 30 s, and the number open climbs past the limit.

Adding the cap on calls in flight (run **F7**, same conditions) holds file descriptors at exactly the cap plus the reserved ones, 831 + 100 = 931, and refuses nothing.

![Timelines for T2 (token buckets) and F7 (guarded), no batching, degraded vendor. T2's file descriptors reach the limit within 8 seconds and 1,757 calls are refused; F7's level off at 931 and none are refused.](fanout-results/rate-limiting-T2-vs-F7.png)

## Capping calls in flight makes batching unnecessary

With a healthy vendor and no batching, the ski-lift (run **A2**) runs out of file descriptors, refusing 1,762 calls, even though every endpoint stays healthy. Its pacing lets about 250 calls start per second, and at the vendor's normal response times that keeps more calls open than the Lambda has file descriptors for.

The guarded limiter under the same conditions (run **F**) peaks at 871 and refuses nothing. With nothing batched it completes **4.67 elements per second**, against **1.45** for the ski-lift with batches of 60 (run **A**): 3.2 times faster.

Smaller batches aren't a dependable alternative. Batches of 30 avoided running out (runs C and D), but cut throughput to 0.12–0.16 elements per second against the degraded vendor, and adding 5 calls per element took the vendor down again (run D).

![Timelines for A2 (ski-lift) and F (guarded), no batching, healthy vendor. A2's file descriptors stay at the limit for about 45 seconds and 1,762 calls are refused; F's level off around 830, none are refused, and 532 elements complete in 114 seconds.](fanout-results/no-batching-A2-vs-F.png)

## All runs

| Run | Limiter | Batching | Vendor | Peak file descriptors | Calls refused | Elements complete (of 600) | Elements/s |
|---|---|---|---|---|---|---|---|
| A | ski-lift | 60 | healthy | 764 | 0 | 535 | 1.45 |
| B | ski-lift | 60 | degraded | 1,024 | 1,166 | 54 | 0.14 |
| B8 | ski-lift | 60 | 80% capacity | 1,024 | 15 | 142 | 0.37 |
| A2 | ski-lift | none | healthy | 1,024 | 1,762 | 253 | 2.32 |
| C | ski-lift | 30 | degraded | 581 | 0 | 109 | 0.16 |
| D | ski-lift | 30, 35 calls/element | degraded | 609 | 0 | 81 | 0.12 |
| T | token buckets | 60 | degraded | 825 | 0 | 59 | 0.16 |
| T2 | token buckets | none | degraded | 1,024 | 1,757 | 6 | 0.07 |
| E | guarded | 60 | healthy | 591 | 0 | 532 | 1.46 |
| E7 | guarded | 60 | degraded | 803 | 0 | 54 | 0.15 |
| F | guarded | none | healthy | 871 | 0 | 532 | 4.67 |
| F7 | guarded | none | degraded | 931 | 0 | 80 | 0.26 |
| F7B | guarded, per-endpoint caps | none | degraded | 928 | 0 | 12 | 0.04 |

"Batching 60" means batches of 60 elements, each finishing before the next starts. Response times are random, so exact numbers vary from run to run, but the pattern doesn't.

![Bar charts for all 13 runs: complete elements per second, peak file descriptors, and calls refused. Ski-lift in blue, token buckets in orange, guarded in green.](fanout-results/summary.png)

## Reproducing these results

From the repository root, with the .NET 10 SDK:

```bash
./experiments.sh            # all 13 runs, about 75 minutes; or name runs: ./experiments.sh B E7
python3 -m venv .venv && .venv/bin/pip install -r plots/requirements.txt
.venv/bin/python plots/plot_runs.py timeline B E7
.venv/bin/python plots/plot_runs.py summary A B B8 A2 C D T T2 E E7 F F7 F7B --no-limit-check
```

The [README](../README.md) describes every option and how each limiter works.
