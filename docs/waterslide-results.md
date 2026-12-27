# The waterslide vs. token buckets: simulation results

The **waterslide** is the ski-lift with one change: a seat is freed when the call it started *finishes*, not when its 1 s wait ends. This caps the calls in flight on each endpoint. These runs compare it with **token buckets**, which pace calls at the rate limit and cap calls in flight separately.

**In short:**

- Neither ran out of file descriptors in any run.
- When the vendor is fast, they're equally fast.
- When the vendor takes ~3 s per call, the token buckets process elements about **3 times faster**.
- The waterslide stays within the rate limit only with the 1 s wait and with seats equal to the rate limit. Changing either sends far more calls than the limit allows.

The simulation itself (the Lambda's file descriptors, the vendor's behaviour under load) is described in [the earlier results](fanout-results.md#how-the-simulation-works).

## Setup

**The process** calls 13 endpoints for each element:

| Endpoint | Calls per element | Rate limit |
|---|---|---|
| E1 | 16 | 20/s |
| E2 | 4 | 20/s |
| E3–E13 | 1 each | 20/s |

The 20/s limits are placeholders until we have the vendor's real numbers. Each run processes 200 elements in batches of 20, each batch finishing before the next starts. The vendor is healthy: its capacity matches its limits.

**Two kinds of vendor:**

| | Response times | Average | Under 1 s |
|---|---|---|---|
| **Slow** (under load from elsewhere) | 0.9–7 s | ~3 s | 5% |
| **Fast** | 20–60 ms | ~36 ms | all |

**The limiters:**

| Limiter | Calls in flight | Pace |
|---|---|---|
| **Waterslide** | Seats per endpoint, held from the start of the 1 s wait until the call finishes | Each seat starts at most one call per (1 s + response time) |
| **Per-endpoint caps** | A `ConcurrencyLimiter` per endpoint | A `TokenBucketRateLimiter` per endpoint, at 90% of its limit |
| **Guarded** | One `ConcurrencyLimiter` across all endpoints, capped at 831 | Same token buckets |

**Seats** are calls allowed in flight per endpoint, in two configurations:

| Configuration | E1 | E2 | E3–E13 | Total |
|---|---|---|---|---|
| **rate** | 20 | 20 | 20 each | 260 |
| **× calls** (rate × calls per element) | 320 | 80 | 20 each | 620 |

## Why the waterslide is slow when calls are slow

![Illustration with a 4/s limit and 3 s calls. Top: 4 waterslide seats, each a grey 1 s wait followed by a 3 s call, so 4 calls start every 4 s. Bottom: token-bucket calls starting every 250 ms, 12 overlapping at once.](waterslide-results/seats.png)

This is an illustration, not a run. Each bar is one call.

- **Top:** a waterslide seat (one row) can't start another call until its call finishes, so its pace depends on how slow the vendor is. With 3 s calls, 4 seats start 1 call per second, a quarter of the limit.
- **Bottom:** the token bucket starts calls at the limit whatever the response time. Slow calls just mean more calls overlap: limit × response time, here 4 × 3 = 12.

## With a slow vendor, the waterslide takes 3 times as long

![Timelines for WS (waterslide), CSX (per-endpoint caps sized rate × calls) and GS (guarded) with ~3 s responses, on the same time axis. WS takes 677 s for 200 elements; CSX and GS take about 228 s. None comes near the file descriptor limit, and every endpoint stays healthy.](waterslide-results/slow-vendor-WS-CSX-GS.png)

All three columns share one time axis, so the run lengths compare directly.

- **Elements (bottom):** the waterslide's line climbs a third as steeply. It took 677 s for the 200 elements; the other two took about 228 s.
- **E1 calls per second (second panel):** the waterslide averages about 5 of its 20 allowed calls per second. The token buckets run at 18 until each batch's calls are used up.
- **File descriptors (top):** all three peak at around 360 of 1,024, and every endpoint stays healthy.

Per-endpoint caps (CSX) do as well as the guarded limiter. Separate pacing is what makes it faster, not the single cap across endpoints. That needs enough seats, though: with 20 per endpoint (run CS in the chart below), E1 can only have 20 calls open, and with 3 s calls that's about 7 per second.

## Two ways the waterslide goes over the rate limit

![Timelines for WF (waterslide), WNF (waterslide without the 1 s wait) and WSX (waterslide with seats × calls). WF stays at the 20/s limit and completes 176 elements. WNF sends E1 140 calls in a second and WSX 320; E1 goes down repeatedly and fewer than 35 elements complete in each.](waterslide-results/over-the-limit-WF-WNF-WSX.png)

Read the second panel, E1's calls per second. The dashed line near the bottom is the 20/s limit.

- **WF, fast vendor, as designed:** E1 stays at the limit and every endpoint stays healthy.
- **WNF, fast vendor, no 1 s wait:** each seat starts its next call as soon as the last finishes, about 35 ms later. Each batch sends E1 140 calls in a second, 7 times its limit. E1 goes down (red, third panel) and most elements fail.
- **WSX, slow vendor, seats × calls:** E1 has 320 seats, and they all finish their 1 s wait together, so 320 calls go out in one second, 16 times its limit. Giving the busy endpoint more seats raises its rate along with its calls in flight.

## All runs

![Bar charts for the eight runs, with each run's average response time under its name: complete elements per second, peak file descriptors (no run ran out), and the busiest second at the worst endpoint divided by its limit. Waterslide in yellow, per-endpoint caps in pink, guarded in green.](waterslide-results/summary.png)

| Run | Limiter | Seats | Vendor | Elements/s | Elements in 15 min | Busiest second ÷ limit |
|---|---|---|---|---|---|---|
| WS | waterslide | rate | slow | 0.27 | ~240 | 1 |
| WSX | waterslide | × calls | slow | 0.07 | ~60 | **16** |
| CS | per-endpoint caps | rate | slow | 0.37 | ~330 | 1 |
| CSX | per-endpoint caps | × calls | slow | 0.79 | ~710 | 1 |
| GS | guarded | — | slow | 0.78 | ~700 | 1 |
| WF | waterslide | rate | fast | 1.06 | ~950 | 1 |
| WNF | waterslide, no 1 s wait | rate | fast | 0.05 | ~45 | **7** |
| GF | guarded | — | fast | 1.11 | ~1,000 | 1 |

"Elements in 15 min" is elements per second × 900 s: roughly what one Lambda invocation could process before its 15-minute timeout.

About 10% of elements fail in every run, even with a healthy vendor. The simulated vendor rejects about 0.4% of calls with a 4xx, and each element makes 31 calls with no retries.

## Reproducing these results

From the repository root, with the .NET 10 SDK:

```bash
./experiments.sh --parallel waterslide     # all 8 runs at once, about 12 minutes
python3 -m venv .venv && .venv/bin/pip install -r plots/requirements.txt
.venv/bin/python plots/seat_diagram.py
.venv/bin/python plots/plot_runs.py timeline WS CSX GS --shared-time
.venv/bin/python plots/plot_runs.py timeline WF WNF WSX --rate-max 340
.venv/bin/python plots/plot_runs.py summary WS WSX CS CSX GS WF WNF GF --limit-window 1
```

The [README](../README.md) describes every option and limiter.
