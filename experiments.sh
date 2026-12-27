#!/usr/bin/env bash
# Runs the fan-out experiments that compare rate-limiting strategies. See "The fan-out experiments" in README.md.
#
# Usage: ./experiments.sh [--parallel] [run ... | waterslide]
#   With no run names, runs the original 13, one after another (about 75 minutes). "waterslide" runs the
#   13-endpoint waterslide comparison instead (about 15 minutes with --parallel). Each run's summary goes to
#   logs/experiments/<run>.txt and its per-request log to logs/experiments/<run>.log. --parallel starts the
#   runs at the same time: they are mostly waiting, so it's much faster, but the extra CPU contention adds
#   timing jitter, which affects whether the ski-lift goes over the vendor's limit.
set -euo pipefail
cd "$(dirname "$0")"

# Shared by every run. The refactor tested in integration batched 60 elements, each batch finishing before the next.
FANOUT="--scenario fanout --elements 600"
BATCH60="--dispatcher batch --batch-size 60 --batch-wait --batch-delay-ms 0"
BATCH30="--dispatcher batch --batch-size 30 --batch-wait --batch-delay-ms 0"

# A degraded vendor: endpoints whose real capacity is 70% of what they advertise. The ski-lift then sends them
# 1.43x their capacity and the token buckets 1.29x, both enough to take them down.
DEGRADED="--capacity-factor 0.7"

# The core runs (A, B, A2, T2 and their guarded counterparts) make the case; the others support it.
declare -A RUNS=(
  # --- The refactor's limiter: a ski-lift per endpoint ---
  # Core: the refactor as tested. Ski-lift, batches of 60, healthy vendor.
  [A]="$FANOUT --limiter skilift $BATCH60"
  # Core: the failure seen during integration testing. The refactor against the degraded vendor.
  [B]="$FANOUT --limiter skilift $BATCH60 $DEGRADED"
  # Core: the ski-lift without batching, healthy vendor.
  [A2]="$FANOUT --limiter skilift --dispatcher dumptruck"
  # Supporting: the refactor against a vendor at 80% capacity.
  [B8]="$FANOUT --limiter skilift $BATCH60 --capacity-factor 0.8"
  # Supporting: tuning the batch size down to survive the degraded vendor.
  [C]="$FANOUT --limiter skilift $BATCH30 $DEGRADED"
  # Supporting: the tuned batch size after a code change adds 5 calls per element.
  [D]="$FANOUT --limiter skilift $BATCH30 $DEGRADED --profile grown"

  # --- Rate limiting alone: token buckets, within limits and with cancellation, no connection tracking ---
  # Core: without batching, against the degraded vendor.
  [T2]="$FANOUT --limiter tokenbucket --dispatcher dumptruck $DEGRADED"
  # Supporting: with the refactor's batching, against the degraded vendor.
  [T]="$FANOUT --limiter tokenbucket $BATCH60 $DEGRADED"

  # --- The replacement: in-flight cap + token buckets (+ optional bulkheads) ---
  # Core: A's conditions.
  [E]="$FANOUT --limiter guarded $BATCH60"
  # Core: A2's conditions (no batching, healthy vendor).
  [F]="$FANOUT --limiter guarded --dispatcher dumptruck"
  # Core: B's conditions (batches of 60, degraded vendor).
  [E7]="$FANOUT --limiter guarded $BATCH60 $DEGRADED"
  # Core: T2's conditions (no batching, degraded vendor).
  [F7]="$FANOUT --limiter guarded --dispatcher dumptruck $DEGRADED"
  # Supporting: F7 with bulkheads, so the struggling endpoints can't hold every slot.
  [F7B]="$FANOUT --limiter guarded-bulkhead --dispatcher dumptruck $DEGRADED"
)
ORDER=(A B A2 B8 C D T2 T E F E7 F7 F7B)

# --- The waterslide comparison: 13 endpoints at 20/s (E1 called 16 times per element, E2 4 times, the rest once),
# batches of 20, healthy vendor. Seats "rate" = 20 per endpoint (260 in all); "scaled" = 20 x calls per element
# (320 for E1, 80 for E2, 620 in all).
WIDE="--scenario fanout --profile thirteen --elements 200 --dispatcher batch --batch-size 20 --batch-wait --batch-delay-ms 0"
# A vendor under load from elsewhere: 0.9-7 s, averaging 3 s, with 5% of calls under 1 s.
SLOW="--latency-ms 900,7000"
# A fast vendor: 20-60 ms, averaging about 35 ms.
FAST="--latency-ms 20,60"
RUNS+=(
  [WS]="$WIDE $SLOW --limiter waterslide --seats rate"
  [WSX]="$WIDE $SLOW --limiter waterslide --seats scaled"
  [CS]="$WIDE $SLOW --limiter capped --seats rate"
  [CSX]="$WIDE $SLOW --limiter capped --seats scaled"
  [GS]="$WIDE $SLOW --limiter guarded"
  [WF]="$WIDE $FAST --limiter waterslide --seats rate"
  [WNF]="$WIDE $FAST --limiter waterslide-nowait --seats rate"
  [GF]="$WIDE $FAST --limiter guarded"
)
WATERSLIDE_ORDER=(WS WSX CS CSX GS WF WNF GF)

parallel=false
if [[ "${1:-}" == "--parallel" ]]; then parallel=true; shift; fi
selected=("$@")
if [[ ${#selected[@]} -eq 0 ]]; then selected=("${ORDER[@]}"); fi
if [[ "${selected[*]}" == "waterslide" ]]; then selected=("${WATERSLIDE_ORDER[@]}"); fi
for run in "${selected[@]}"; do
  if [[ -z "${RUNS[$run]:-}" ]]; then echo "Unknown run '$run'. Runs: ${ORDER[*]} ${WATERSLIDE_ORDER[*]} (or 'waterslide')" >&2; exit 2; fi
done

dotnet build --nologo -v q ConcurrencyLimits.slnx
out=logs/experiments
mkdir -p "$out"

run_one() {
  local run=$1
  # shellcheck disable=SC2086 # the options are meant to split into words
  dotnet run --no-build --project ConcurrencyLimits -- ${RUNS[$run]} --log-file "$out/$run.log" > "$out/$run.txt" 2>&1
  echo "Finished $run: $(grep -E 'Elements:' "$out/$run.txt" | sed 's/^\[[^]]*\] //')"
}

for run in "${selected[@]}"; do
  echo "Starting $run: ${RUNS[$run]}"
  if $parallel; then run_one "$run" & else run_one "$run"; fi
done
wait
echo "Summaries are in $out/"
