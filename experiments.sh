#!/usr/bin/env bash
# Runs the fan-out experiments that compare rate-limiting strategies. See "The fan-out experiments" in README.md.
#
# Usage: ./experiments.sh [--parallel] [run ...]
#   With no run names, runs them all, one after another (about 45 minutes). Each run's summary goes to
#   logs/experiments/<run>.txt and its per-request log to logs/experiments/<run>.log. --parallel starts the
#   runs at the same time: they are mostly waiting, so it's much faster, but the extra CPU contention adds
#   timing jitter, which affects whether the ski-lift goes over the vendor's limit.
set -euo pipefail
cd "$(dirname "$0")"

# Shared by every run: production batching is 60 elements, each batch finishing before the next starts.
FANOUT="--scenario fanout --elements 600"
BATCH60="--dispatcher batch --batch-size 60 --batch-wait --batch-delay-ms 0"
BATCH30="--dispatcher batch --batch-size 30 --batch-wait --batch-delay-ms 0"

# The core runs, A, B and T2, make the case; the others support it.
declare -A RUNS=(
  # Core: production as it ran. Ski-lift, batches of 60, healthy vendor.
  [A]="$FANOUT --limiter skilift $BATCH60"
  # Core: the incident. Production with endpoints whose real capacity is 80% of what they advertise.
  [B]="$FANOUT --limiter skilift $BATCH60 --capacity-factor 0.8"
  # Core: replacing the ski-lift with token buckets (within limits, with cancellation) but without
  # tracking connections or batching, against B's vendor.
  [T2]="$FANOUT --limiter tokenbucket --dispatcher dumptruck --capacity-factor 0.8"
  # Supporting: the ski-lift without batching, healthy vendor.
  [A2]="$FANOUT --limiter skilift --dispatcher dumptruck"
  # Supporting: tuning the batch size down to survive B's vendor.
  [C]="$FANOUT --limiter skilift $BATCH30 --capacity-factor 0.8"
  # Supporting: the tuned batch size after a code change adds 5 calls per element.
  [D]="$FANOUT --limiter skilift $BATCH30 --capacity-factor 0.8 --profile grown"
  # Supporting: token buckets with production's batching, against B's vendor.
  [T]="$FANOUT --limiter tokenbucket $BATCH60 --capacity-factor 0.8"
)
ORDER=(A B T2 A2 C D T)

parallel=false
if [[ "${1:-}" == "--parallel" ]]; then parallel=true; shift; fi
selected=("$@")
if [[ ${#selected[@]} -eq 0 ]]; then selected=("${ORDER[@]}"); fi
for run in "${selected[@]}"; do
  if [[ -z "${RUNS[$run]:-}" ]]; then echo "Unknown run '$run'. Runs: ${ORDER[*]}" >&2; exit 2; fi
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
