"""Compare two dump sets frame-by-frame (A vs B) for the radiance-cascade A/B runs.

Usage:  python tools/ab_image_diff.py <dirA> <dirB> [names...]
        [--max-diff N] [--max-luma-delta N]

Both directories are expected to hold the same PNG names (the seqNN_*.png files the mod
writes from DumpPasses). For every file present in both, report the mean absolute
difference per channel and the share of pixels whose luma moved by more than 8/255 - the
second number is the one that says "visible", because a 0.5% mean delta concentrated on
an emissive wall is a different thing from a 0.5% delta spread over the whole screen.

A file missing from either side, or an image size mismatch, is an error and the script
returns non-zero (2 for bad arguments/directories, 1 for missing/mismatched/corrupt data).
Images are never resized: a size mismatch means the two runs used a different resolution,
which makes every other number meaningless.

--max-diff N         fail when an image's mean absolute per-channel difference exceeds N
                     (0..255 scale).
--max-luma-delta N   fail when |mean luma(A) - mean luma(B)| exceeds N (0..255 scale).
Without either threshold the script only reports statistics, but I/O and size errors still
return non-zero.
"""
import argparse
import os
import sys

import numpy as np
from PIL import Image


def load(path):
    with Image.open(path) as im:
        return np.asarray(im.convert("RGBA"), dtype=np.int16)


def main(argv):
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("a_dir")
    ap.add_argument("b_dir")
    ap.add_argument("names", nargs="*", help="optional substrings of PNG names to compare")
    ap.add_argument("--max-diff", type=float, default=None,
                    help="max allowed mean absolute per-channel difference (0..255)")
    ap.add_argument("--max-luma-delta", type=float, default=None,
                    help="max allowed absolute mean-luma difference (0..255)")
    args = ap.parse_args(argv[1:])

    for label, d in (("A", args.a_dir), ("B", args.b_dir)):
        if not os.path.isdir(d):
            print(f"ERROR: {label} directory not found: {d}", file=sys.stderr)
            return 2

    errors = []
    threshold_failures = []
    all_a = sorted(f for f in os.listdir(args.a_dir) if f.lower().endswith(".png"))
    all_b = sorted(f for f in os.listdir(args.b_dir) if f.lower().endswith(".png"))

    if args.names:
        for token in args.names:
            if not any(token in f for f in all_a):
                errors.append(f"no PNG matching '{token}' in A: {args.a_dir}")
            if not any(token in f for f in all_b):
                errors.append(f"no PNG matching '{token}' in B: {args.b_dir}")
        selected_a = [f for f in all_a if any(w in f for w in args.names)]
        selected_b = [f for f in all_b if any(w in f for w in args.names)]
    else:
        selected_a, selected_b = all_a, all_b

    for f in sorted(set(selected_a) - set(selected_b)):
        errors.append(f"{f}: present in A but missing from B")
    for f in sorted(set(selected_b) - set(selected_a)):
        errors.append(f"{f}: present in B but missing from A")
    names = sorted(set(selected_a) & set(selected_b))
    if not names:
        errors.append("no shared png names")

    print(f"{'file':34} {'size':>11} {'mean|d|':>8} {'p99|d|':>7} {'>8/255':>8}  verdict")
    worst = []
    for name in names:
        a_path = os.path.join(args.a_dir, name)
        b_path = os.path.join(args.b_dir, name)
        try:
            a = load(a_path)
            b = load(b_path)
        except Exception as e:
            errors.append(f"{name}: cannot read image ({e})")
            continue
        if a.shape != b.shape:
            msg = (f"{a.shape[1]}x{a.shape[0]} vs {b.shape[1]}x{b.shape[0]}")
            print(f"{name:34} {msg}  SIZE MISMATCH")
            errors.append(f"{name}: size mismatch ({msg})")
            continue
        d = np.abs(a - b)
        rgb = d[..., :3]
        luma = rgb.mean(axis=2)
        mean = float(rgb.mean())
        p99 = float(np.percentile(rgb, 99))
        moved = float((luma > 8).mean() * 100.0)
        la = float((0.2126 * a[..., 0] + 0.7152 * a[..., 1] + 0.0722 * a[..., 2]).mean())
        lb = float((0.2126 * b[..., 0] + 0.7152 * b[..., 1] + 0.0722 * b[..., 2]).mean())
        luma_delta = abs(la - lb)
        verdict = "identical" if mean == 0.0 else (
            "minor" if moved < 0.5 else "visible" if moved < 5.0 else "BIG")
        if args.max_diff is not None and mean > args.max_diff:
            verdict += "  > max-diff"
            threshold_failures.append(f"{name}: mean|d| {mean:.3f} > {args.max_diff:g}")
        if args.max_luma_delta is not None and luma_delta > args.max_luma_delta:
            verdict += "  > max-luma-delta"
            threshold_failures.append(
                f"{name}: |luma delta| {luma_delta:.3f} > {args.max_luma_delta:g}")
        print(f"{name:34} {a.shape[1]:>5}x{a.shape[0]:<5} {mean:8.3f} {p99:7.1f} {moved:7.2f}%  {verdict}")
        worst.append((moved, name))

    if worst:
        worst.sort(reverse=True)
        print("\nmost changed:", ", ".join(f"{n} {m:.2f}%" for m, n in worst[:5]))

    if errors:
        print("\nERRORS:", file=sys.stderr)
        for e in errors:
            print("  - " + e, file=sys.stderr)
    if threshold_failures:
        print("\nTHRESHOLD FAILURES:", file=sys.stderr)
        for e in threshold_failures:
            print("  - " + e, file=sys.stderr)
    return 1 if (errors or threshold_failures) else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))