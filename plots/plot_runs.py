"""Plots fan-out runs from their event CSVs (written by --events-file; experiments.sh writes one per run).

Two figures:

  timeline  One column per run, panels sharing the run's time axis:
            file descriptors in use, calls per second arriving at one endpoint, every endpoint's health,
            and elements completed and failed. Columns share y scales so runs compare directly.
  summary   One bar per run for each headline number: complete elements per second, peak FDs,
            calls refused an FD, and the worst endpoint's busiest 5 s against its limit.

Usage (from the repository root, after `python3 -m venv .venv && .venv/bin/pip install -r plots/requirements.txt`):

  .venv/bin/python plots/plot_runs.py timeline A B T2         # runs by name, from logs/experiments/
  .venv/bin/python plots/plot_runs.py summary A B A2 T2 E F E7 F7
  .venv/bin/python plots/plot_runs.py timeline path/to/run.events.csv --endpoint E4 --out my.png
"""

from __future__ import annotations

import argparse
import csv
import re
from dataclasses import dataclass, field
from pathlib import Path

import matplotlib

matplotlib.use("Agg")  # Files only; no display needed.
import matplotlib.pyplot as plt  # noqa: E402
import numpy as np  # noqa: E402

DEFAULT_DIR = Path("logs/experiments")
COMPLIANCE_WINDOW_S = 5.0  # the summary's default; --limit-window changes it

# Colours from the validated reference palette (light mode). Status colours mean status only.
SURFACE = "#ffffff"
TEXT = "#191919"
TEXT_2 = "#666666"
GRID = "#e6e6e6"
SERIES = ["#257de0", "#f47230", "#00b894", "#f2a600", "#ee7fac"]  # categorical slots 1-5, in fixed order
GOOD, WARNING, CRITICAL = "#0aac23", "#fbb315", "#dc3c3d"
HEALTH_COLOURS = {"Healthy": GOOD, "Strained": WARNING, "Down": CRITICAL}


@dataclass
class Run:
    name: str
    limiter: str = ""
    dispatcher: str = ""
    description: str = ""
    fd_limit: float = 1024
    fd_reserved: float = 0
    rate_limit: dict[str, float] = field(default_factory=dict)
    capacity: dict[str, float] = field(default_factory=dict)
    fd_steps: list[tuple[float, float]] = field(default_factory=list)  # (t_s, FDs in use after the event)
    fd_errors: list[float] = field(default_factory=list)
    arrivals: dict[str, list[float]] = field(default_factory=dict)  # endpoint -> times calls opened a socket
    health: dict[str, list[tuple[float, str]]] = field(default_factory=dict)
    elements_ok: list[float] = field(default_factory=list)
    elements_failed: list[float] = field(default_factory=list)
    batch_starts: list[float] = field(default_factory=list)
    first_submit: float = 0.0
    end: float = 0.0

    @property
    def endpoints(self) -> list[str]:
        return sorted(self.rate_limit, key=lambda e: int(re.sub(r"\D", "", e) or 0))

    @property
    def elements(self) -> int:
        m = re.search(r"(\d+) elements", self.description)
        return int(m.group(1)) if m else len(self.elements_ok) + len(self.elements_failed)

    @property
    def capacity_factor(self) -> str:
        m = re.search(r"capacity x([\d.]+)", self.description)
        return m.group(1) if m else "1"

    @property
    def latency(self) -> str:
        """The normal response-time range, if the run changed it from the default."""
        m = re.search(r"latency (\d+)-(\d+)ms", self.description)
        if not m or (m.group(1), m.group(2)) == ("10", "30000"):
            return ""
        lo, hi = (int(v) for v in m.groups())
        fmt = lambda ms: f"{ms / 1000:g} s" if ms >= 1000 else f"{ms} ms"  # noqa: E731
        return f"responses {fmt(lo)}–{fmt(hi)}"

    @property
    def mean_latency(self) -> str:
        """The average normal response time: (max − min) / ln(max / min) for the log-uniform curve."""
        m = re.search(r"latency (\d+)-(\d+)ms", self.description)
        lo, hi = (int(v) for v in m.groups()) if m else (10, 30000)
        ms = (hi - lo) / np.log(hi / lo)
        return f"~{ms / 1000:.2g} s" if ms >= 1000 else f"~{ms:.0f} ms"

    @property
    def title(self) -> str:
        return f"{self.name}: {short_limiter(self.limiter)}, {short_dispatcher(self.dispatcher)}"

    @property
    def subtitle(self) -> str:
        vendor = "healthy vendor" if self.capacity_factor in ("1", "1.0") else f"vendor at {float(self.capacity_factor):.0%} capacity"
        return " · ".join(p for p in (vendor, self.latency, f"{self.elements} elements") if p)

    def peak_fds(self) -> float:
        return max((v for _, v in self.fd_steps), default=self.fd_reserved)

    def complete_per_second(self) -> float:
        duration = self.end - self.first_submit
        return len(self.elements_ok) / duration if duration > 0 else 0.0

    def worst_compliance(self, window_s: float = COMPLIANCE_WINDOW_S) -> tuple[str, float]:
        """The endpoint with the most calls in any window, as a fraction of what its limit allows in that window."""
        worst = ("", 0.0)
        for ep, times in self.arrivals.items():
            allowed = self.rate_limit.get(ep, 0) * window_s
            if allowed <= 0 or not times:
                continue
            t = np.sort(np.asarray(times))
            # For each arrival, how many arrivals fall in [t, t + 5 s).
            counts = np.searchsorted(t, t + window_s, side="left") - np.arange(len(t))
            ratio = counts.max() / allowed
            if ratio > worst[1]:
                worst = (ep, ratio)
        return worst


def short_limiter(text: str) -> str:
    if text.startswith("Waterslide"):
        wait = "" if "wait=1000ms" in text else ", no wait"
        seats = ", seats × calls" if "rate x calls" in text else ""
        return f"waterslide{wait}{seats}"
    if text.startswith("Capped"):
        return "per-endpoint caps" + (" × calls" if "rate x calls" in text else "")
    if text.startswith("SkiLift"):
        return "ski-lift"
    if text.startswith("TokenBucket"):
        return "token buckets"
    if text.startswith("Guarded"):
        cap = re.search(r"max in flight=(\d+)", text)
        return f"guarded (cap {cap.group(1)}{', bulkheads' if 'bulkheads' in text else ''})" if cap else "guarded"
    return text or "?"


def short_dispatcher(text: str) -> str:
    if text.startswith("Dumptruck"):
        return "all at once"
    m = re.match(r"Batch\(size=(\d+)", text)
    if m:
        return f"batches of {m.group(1)}{', waiting' if 'waits for each batch' in text else ''}"
    return text or "?"


def resolve(arg: str, directory: Path) -> tuple[str, Path]:
    path = Path(arg)
    if path.suffix == ".csv" or path.exists():
        name = path.name.removesuffix(".events.csv").removesuffix(".csv")
        return name, path
    return arg, directory / f"{arg}.events.csv"


def load(name: str, path: Path) -> Run:
    run = Run(name)
    first_submit = None
    with path.open(newline="") as f:
        for row in csv.DictReader(f):
            t = float(row["t_ms"]) / 1000
            event, ep, value, detail = row["event"], row["endpoint"], row["value"], row["detail"]
            run.end = max(run.end, t)
            if event == "meta":
                if detail.startswith("limiter="):
                    run.limiter = detail.removeprefix("limiter=")
                elif detail.startswith("dispatcher="):
                    run.dispatcher = detail.removeprefix("dispatcher=")
                elif detail.startswith("scenario="):
                    run.description = detail.removeprefix("scenario=")
                elif detail == "fd_limit":
                    run.fd_limit = float(value)
                elif detail == "fd_reserved":
                    run.fd_reserved = float(value)
                elif detail == "rate_limit":
                    run.rate_limit[ep] = float(value)
                elif detail == "capacity":
                    run.capacity[ep] = float(value)
            elif event == "submit":
                first_submit = t if first_submit is None else min(first_submit, t)
            elif event in ("open", "close"):
                run.fd_steps.append((t, float(value)))
                if event == "open":
                    run.arrivals.setdefault(ep, []).append(t)
            elif event == "fd_error":
                run.fd_errors.append(t)
            elif event == "health":
                run.health.setdefault(ep, []).append((t, detail))
            elif event == "element_ok":
                run.elements_ok.append(t)
            elif event == "element_failed":
                run.elements_failed.append(t)
            elif event == "batch_start":
                run.batch_starts.append(t)
    if not run.description:
        raise SystemExit(f"{path}: no run settings found; is this an events file from --scenario fanout?")
    run.first_submit = first_submit or 0.0
    run.fd_steps.sort()
    for transitions in run.health.values():
        transitions.sort()
    return run


def style_axis(ax, ylabel: str | None = None) -> None:
    ax.set_facecolor(SURFACE)
    ax.grid(axis="y", color=GRID, linewidth=0.8)
    ax.set_axisbelow(True)
    for side in ("top", "right"):
        ax.spines[side].set_visible(False)
    for side in ("left", "bottom"):
        ax.spines[side].set_color(GRID)
    ax.tick_params(colors=TEXT_2, labelsize=8, length=0)
    if ylabel:
        ax.set_ylabel(ylabel, color=TEXT_2, fontsize=9)


def plot_fds(ax, run: Run, ymax: float) -> None:
    times = [0.0] + [t for t, _ in run.fd_steps] + [run.end]
    values = [run.fd_reserved] + [v for _, v in run.fd_steps] + [run.fd_steps[-1][1] if run.fd_steps else run.fd_reserved]
    for start in run.batch_starts:
        ax.axvline(start, color=GRID, linewidth=0.8, zorder=0)
    ax.step(times, values, where="post", color=SERIES[0], linewidth=1.2)
    ax.axhline(run.fd_limit, color=CRITICAL, linewidth=1, linestyle="--")
    # x in axes coordinates, so labels sit at the panel's right edge whatever its time range.
    ax.text(1.0, run.fd_limit, f"FD limit {run.fd_limit:.0f} ", color=TEXT_2, fontsize=8, ha="right", va="bottom",
            transform=ax.get_yaxis_transform())
    ax.axhline(run.fd_reserved, color=TEXT_2, linewidth=0.8, linestyle=":")
    ax.text(1.0, run.fd_reserved, f"reserved {run.fd_reserved:.0f} ", color=TEXT_2, fontsize=8, ha="right", va="bottom",
            transform=ax.get_yaxis_transform())
    if run.fd_errors:
        ax.plot(run.fd_errors, [ymax * 0.985] * len(run.fd_errors), "|", color=CRITICAL, markersize=8, alpha=0.5)
        verdict, colour = f"Out of FDs: {len(run.fd_errors):,} calls refused", CRITICAL
    else:
        verdict, colour = f"Never ran out (peak {run.peak_fds():.0f})", TEXT
    ax.text(0.01, 0.9, verdict, transform=ax.transAxes, color=colour, fontsize=9, fontweight="bold", va="top",
            bbox={"facecolor": SURFACE, "edgecolor": "none", "alpha": 0.9, "pad": 2}, zorder=5)
    ax.set_ylim(0, ymax)


def plot_arrivals(ax, run: Run, endpoint: str, ymax: float) -> None:
    limit = run.rate_limit.get(endpoint, 0)
    capacity = run.capacity.get(endpoint, 0)
    times = np.asarray(run.arrivals.get(endpoint, []))
    bin_s = 0.1
    edges = np.arange(0, run.end + bin_s, bin_s)
    counts, _ = np.histogram(times, bins=edges)
    per_1s = np.convolve(counts, np.ones(10), mode="full")[: len(counts)]  # calls in the last 1 s
    per_5s = np.convolve(counts, np.ones(50), mode="full")[: len(counts)] / 5  # average rate over the last 5 s
    x = edges[1:]
    ax.plot(x, per_1s, color=SERIES[0], linewidth=1.0, label="last 1 s")
    ax.plot(x, per_5s, color=SERIES[1], linewidth=1.6, label="5 s average")
    ax.axhline(limit, color=TEXT, linewidth=1, linestyle="--")
    ax.text(0, limit, f" limit {limit:.0f}/s", color=TEXT_2, fontsize=8, va="bottom")
    if capacity and capacity < limit:
        ax.axhline(capacity, color=TEXT_2, linewidth=1, linestyle=":")
        ax.text(1.0, capacity, f"real capacity {capacity:.0f}/s ", color=TEXT_2, fontsize=8, ha="right", va="top",
                transform=ax.get_yaxis_transform())
    ax.set_ylim(0, ymax)


def plot_health(ax, run: Run) -> None:
    endpoints = run.endpoints
    for row, ep in enumerate(endpoints):
        transitions = [(0.0, "Healthy")] + run.health.get(ep, []) + [(run.end, "")]
        for (start, state), (stop, _) in zip(transitions, transitions[1:]):
            if stop > start and state:
                # A 2px-ish surface gap between rows keeps the strips distinct.
                ax.broken_barh([(start, stop - start)], (row + 0.1, 0.8), color=HEALTH_COLOURS[state], linewidth=0)
    ax.set_yticks([i + 0.5 for i in range(len(endpoints))], endpoints)
    ax.set_ylim(len(endpoints), 0)  # E1 at the top
    ax.grid(False)


def plot_elements(ax, run: Run, total: int) -> None:
    ok, failed = len(run.elements_ok), len(run.elements_failed)
    # Direct labels at the lines' ends, nudged apart when the two counts are close; text stays in text colours.
    gap = total * 0.07
    label_y = {"complete": float(ok), "failed": float(failed)}
    if abs(ok - failed) < gap:
        upper, lower = ("complete", "failed") if ok >= failed else ("failed", "complete")
        middle = (ok + failed) / 2
        label_y[upper], label_y[lower] = middle + gap / 2, max(middle - gap / 2, 0)
    for times, colour, label in ((run.elements_ok, GOOD, "complete"), (run.elements_failed, CRITICAL, "failed")):
        t = np.sort(np.asarray(times))
        ax.step(np.concatenate([[0], t, [run.end]]), np.concatenate([[0], np.arange(1, len(t) + 1), [len(t)]]),
                where="post", color=colour, linewidth=1.6)
        ax.text(run.end, label_y[label], f" {len(t)} {label}", color=TEXT, fontsize=8, va="center", ha="left", clip_on=False)
    ax.set_ylim(0, total * 1.05)


def timeline(runs: list[Run], endpoint: str, out: Path, rate_max: float | None = None, shared_time: bool = False) -> None:
    rows = [("File descriptors in use", 3.0), (f"{endpoint} calls arriving per second", 2.2),
            ("Endpoint health", 2.0), ("Elements", 1.8)]
    fig, axes = plt.subplots(len(rows), len(runs), figsize=(5.4 * len(runs) + 0.8, 10.5), squeeze=False,
                             gridspec_kw={"height_ratios": [h for _, h in rows], "hspace": 0.35, "wspace": 0.28},
                             sharex=True if shared_time else "col")
    fig.patch.set_facecolor(SURFACE)
    fd_max = max(r.fd_limit for r in runs) * 1.08
    rate_max = rate_max or max(max(r.rate_limit.get(endpoint, 0) for r in runs) * 1.6, 1)
    total = max(r.elements for r in runs)
    for col, run in enumerate(runs):
        ax_fd, ax_rate, ax_health, ax_el = axes[:, col]
        for ax, (label, _) in zip(axes[:, col], rows):
            style_axis(ax, label if col == 0 else None)
        plot_fds(ax_fd, run, fd_max)
        plot_arrivals(ax_rate, run, endpoint, rate_max)
        plot_health(ax_health, run)
        plot_elements(ax_el, run, total)
        # Long titles step down a size so they don't run into the next column's.
        ax_fd.set_title(f"{run.title}\n", color=TEXT, fontsize=11 if len(run.title) <= 50 else 9.5, fontweight="bold", loc="left")
        ax_fd.text(0, 1.02, run.subtitle, transform=ax_fd.transAxes, color=TEXT_2, fontsize=9)
        ax_el.set_xlabel("seconds", color=TEXT_2, fontsize=9)
        ax_el.set_xlim(0, max(r.end for r in runs) if shared_time else run.end)

    # One legend per panel type, in the first column; it names every colour so identity is never colour alone.
    axes[1, 0].legend(loc="upper right", fontsize=8, frameon=False, labelcolor=TEXT)
    handles = [plt.Rectangle((0, 0), 1, 1, color=c) for c in HEALTH_COLOURS.values()]
    axes[2, 0].legend(handles, HEALTH_COLOURS.keys(), loc="lower left", bbox_to_anchor=(0, 1.0), ncol=3,
                      fontsize=8, frameon=False, labelcolor=TEXT, handlelength=1.2, borderaxespad=0.2)
    out.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out, dpi=130, bbox_inches="tight", facecolor=SURFACE)
    print(f"Wrote {out}")


def summary(runs: list[Run], out: Path, limit_check: bool = True, limit_window_s: float = COMPLIANCE_WINDOW_S) -> None:
    families = {"ski-lift": SERIES[0], "token buckets": SERIES[1], "guarded": SERIES[2],
                "waterslide": SERIES[3], "per-endpoint caps": SERIES[4]}

    def family(run: Run) -> str:
        return next((f for f in families if short_limiter(run.limiter).startswith(f)), "ski-lift")

    names = [r.name for r in runs]
    colours = [families[family(r)] for r in runs]
    refused = [len(r.fd_errors) for r in runs]
    metrics = [
        ("Complete elements per second", [r.complete_per_second() for r in runs], None, "{:.2f}"),
        ("Peak file descriptors in use" + ("" if any(refused) else " (no run ran out)"), [r.peak_fds() for r in runs],
         ("FD limit", max(r.fd_limit for r in runs)), "{:.0f}"),
        ("Calls refused an FD", refused, None, "{:,}"),
        (f"Busiest {limit_window_s:g} s at worst endpoint ÷ its limit", [r.worst_compliance(limit_window_s)[1] for r in runs],
         ("limit", 1.0), "{:.2g}"),
    ]
    if not any(refused):
        del metrics[2]  # all zeros; the peak-FD panel's title says so
    if not limit_check:
        metrics = metrics[:-1]
    fig, axes = plt.subplots(len(metrics), 1, figsize=(max(6.0, 0.9 * len(runs) + 2), 2.5 * len(metrics)), sharex=True,
                             gridspec_kw={"hspace": 0.45})
    fig.patch.set_facecolor(SURFACE)
    x = np.arange(len(runs))
    for ax, (title, values, reference, fmt) in zip(axes, metrics):
        style_axis(ax)
        ax.bar(x, values, width=0.62, color=colours, edgecolor=SURFACE, linewidth=2)
        for xi, v in zip(x, values):
            ax.text(xi, v, fmt.format(v), ha="center", va="bottom", fontsize=8, color=TEXT)
        if reference:
            label, y = reference
            ax.axhline(y, color=CRITICAL, linewidth=1, linestyle="--")
            # Outside the bars' area, so it never collides with a value label.
            ax.text(len(runs) - 0.45, y, f" {label}", color=TEXT_2, fontsize=8, ha="left", va="center", clip_on=False)
        top = max(max(values, default=0), reference[1] if reference else 0)
        ax.set_ylim(0, top * 1.2 if top else 1)
        ax.set_title(title, color=TEXT, fontsize=10, loc="left")
    # When the runs' response times differ, each tick says what they averaged.
    if len({r.mean_latency for r in runs}) > 1:
        names = [f"{r.name}\n{r.mean_latency}" for r in runs]
    axes[-1].set_xticks(x, names)
    # Colours stay tied to the family (never re-assigned by position); the legend lists only families shown.
    present = [f for f in families if any(family(r) == f for r in runs)]
    handles = [plt.Rectangle((0, 0), 1, 1, color=families[f]) for f in present]
    axes[0].legend(handles, present, loc="lower right", bbox_to_anchor=(1, 1.12), ncol=3, fontsize=8,
                   frameon=False, labelcolor=TEXT)
    out.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(out, dpi=130, bbox_inches="tight", facecolor=SURFACE)
    print(f"Wrote {out}")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("figure", choices=["timeline", "summary"])
    parser.add_argument("runs", nargs="+", help="run names (looked up in --dir) or paths to .events.csv files")
    parser.add_argument("--dir", type=Path, default=DEFAULT_DIR, help=f"where run names are looked up (default: {DEFAULT_DIR})")
    parser.add_argument("--endpoint", default="E1", help="endpoint for the timeline's arrivals panel (default: E1)")
    parser.add_argument("--out", type=Path, help="output PNG (default: <dir>/plots/<figure>-<runs>.png)")
    parser.add_argument("--no-limit-check", action="store_true",
                        help="summary only: leave out the panel comparing each run's busiest 5 s with the vendor's limit")
    parser.add_argument("--rate-max", type=float,
                        help="timeline only: top of the arrivals panel, in calls/s (default: 1.6 x the endpoint's limit)")
    parser.add_argument("--shared-time", action="store_true",
                        help="timeline only: give every column the same time axis, so run lengths compare directly")
    parser.add_argument("--limit-window", type=float, default=COMPLIANCE_WINDOW_S,
                        help=f"summary only: window, in seconds, for the busiest-calls check (default: {COMPLIANCE_WINDOW_S:g})")
    args = parser.parse_args()

    runs = [load(*resolve(arg, args.dir)) for arg in args.runs]
    out = args.out or args.dir / "plots" / f"{args.figure}-{'-'.join(r.name for r in runs)}.png"
    if args.figure == "timeline":
        timeline(runs, args.endpoint, out, args.rate_max, args.shared_time)
    else:
        summary(runs, out, limit_check=not args.no_limit_check, limit_window_s=args.limit_window)


if __name__ == "__main__":
    main()
