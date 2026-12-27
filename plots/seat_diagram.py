"""Draws a schematic of how the waterslide and the token buckets use their seats when every call takes 3 s.

Not data from a run: an illustration with a small limit (4 calls/s) so each seat is visible.

Usage (from the repository root):  .venv/bin/python plots/seat_diagram.py   (writes logs/experiments/plots/seats.png)
"""

from __future__ import annotations

import argparse
from pathlib import Path

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402

from plot_runs import GRID, SERIES, SURFACE, TEXT, TEXT_2, style_axis  # noqa: E402

LIMIT = 4  # calls/s, and the waterslide's seats
CALL_S = 3.0
WAIT_S = 1.0
SPAN_S = 10.0
WAIT_COLOUR = "#c8c8c8"
WATERSLIDE, BUCKETS = SERIES[3], SERIES[2]


def waterslide(ax) -> None:
    for seat in range(LIMIT):
        t = 0.0
        while t < SPAN_S:
            ax.broken_barh([(t, WAIT_S)], (seat + 0.15, 0.7), color=WAIT_COLOUR, linewidth=0)
            ax.broken_barh([(t + WAIT_S, CALL_S)], (seat + 0.15, 0.7), color=WATERSLIDE, edgecolor=SURFACE, linewidth=1.5)
            t += WAIT_S + CALL_S


def buckets(ax) -> None:
    in_flight = int(LIMIT * CALL_S)
    i = 0
    while (start := i / LIMIT) < SPAN_S:
        slot = i % in_flight
        ax.broken_barh([(start, CALL_S)], (slot + 0.15, 0.7), color=BUCKETS, edgecolor=SURFACE, linewidth=1.5)
        i += 1


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", type=Path, default=Path("logs/experiments/plots/seats.png"))
    args = parser.parse_args()

    panels = [
        (waterslide, f"Waterslide: {LIMIT} seats, each waits 1 s, then holds its seat through the 3 s call",
         f"{LIMIT} calls start every 4 s: {LIMIT / (WAIT_S + CALL_S):g} call/s, a quarter of the limit"),
        (buckets, f"Token bucket + in-flight cap: a call starts every {1000 / LIMIT:.0f} ms, at the limit",
         f"{LIMIT} calls/s; {int(LIMIT * CALL_S)} in flight at once (limit × response time)"),
    ]
    rows = [LIMIT, int(LIMIT * CALL_S)]
    fig, axes = plt.subplots(2, 1, figsize=(9, 5.6), sharex=True,
                             gridspec_kw={"height_ratios": rows, "hspace": 0.55})
    fig.patch.set_facecolor(SURFACE)
    for ax, (draw, title, note), n, ylabel in zip(axes, panels, rows, ["seats", "calls in flight"]):
        style_axis(ax, ylabel)
        draw(ax)
        ax.set_ylim(n, 0)
        ax.set_yticks([])
        ax.grid(axis="x", color=GRID, linewidth=0.8)
        ax.grid(axis="y", visible=False)
        ax.set_title(title, color=TEXT, fontsize=10, loc="left")
        ax.set_xlabel(note, color=TEXT_2, fontsize=9, loc="left")
    axes[-1].set_xlim(0, SPAN_S)
    axes[-1].tick_params(labelbottom=True)
    axes[0].tick_params(labelbottom=False)
    handles = [plt.Rectangle((0, 0), 1, 1, color=c) for c in (WAIT_COLOUR, WATERSLIDE, BUCKETS)]
    axes[0].legend(handles, ["1 s wait (seat held, no call)", "call (waterslide)", "call (token bucket)"],
                   loc="lower right", bbox_to_anchor=(1, 1.18), ncol=3, fontsize=8, frameon=False, labelcolor=TEXT)
    fig.suptitle(f"Illustration: a {LIMIT}/s limit, every call takes {CALL_S:g} s (time in seconds)", x=0.125, ha="left", y=1.02,
                 color=TEXT, fontsize=11, fontweight="bold")
    args.out.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(args.out, dpi=130, bbox_inches="tight", facecolor=SURFACE)
    print(f"Wrote {args.out}")


if __name__ == "__main__":
    main()
