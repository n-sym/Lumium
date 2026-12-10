"""Mean luma / alpha of the final composited frame across dump sets.

Usage:  python tools/ab_mean_luma.py <dir> [dir...] [--max-luma-delta N]

Prints the mean RGB, mean luma and the covered share for 08_screen_out.png (the frame the
composite writes back to the screen target). This is the number that has to stay put when a
mode switch is supposed to be a correctness fix rather than a brightness change.

Every directory must contain one of the target images; a missing input, an unreadable
image, or a size mismatch between runs is an error and returns non-zero. --max-luma-delta
fails the script when a run's mean luma differs from the first run by more than N on the
same 0..255 scale the table prints. Without it the script only reports stats, but I/O and
size errors still return non-zero.
"""
import argparse
import os
import sys

import numpy as np
from PIL import Image

TARGETS = ("08_screen_out.png", "00_screen_in.png", "seq00_out.png")


def stats(path):
    with Image.open(path) as im:
        a = np.asarray(im.convert("RGB"), dtype=np.float32)
    luma = 0.2126 * a[..., 0] + 0.7152 * a[..., 1] + 0.0722 * a[..., 2]
    return (a.reshape(-1, 3).mean(axis=0), float(luma.mean()),
            float((luma > 1.0).mean() * 100.0), a.shape[1], a.shape[0])


def main(argv):
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("dirs", nargs="+", help="one passes/ directory per run")
    ap.add_argument("--max-luma-delta", type=float, default=None,
                    help="max allowed |mean luma - first run mean luma| (0..255)")
    args = ap.parse_args(argv[1:])

    errors = []
    threshold_failures = []
    rows = []
    for d in args.dirs:
        if not os.path.isdir(d):
            errors.append(f"input directory not found: {d}")
            continue
        target = next((t for t in TARGETS if os.path.exists(os.path.join(d, t))), None)
        if target is None:
            errors.append(f"no target image ({', '.join(TARGETS)}) in {d}")
            continue
        try:
            rgb, luma, cov, width, height = stats(os.path.join(d, target))
        except Exception as e:
            errors.append(f"{os.path.join(d, target)}: cannot read image ({e})")
            continue
        rows.append((os.path.basename(os.path.abspath(d)), target, rgb, luma, cov,
                     width, height))

    if not rows:
        for e in errors:
            print("ERROR: " + e, file=sys.stderr)
        return 1

    base = rows[0]
    base_luma = base[3]
    for row in rows:
        if (row[5], row[6]) != (base[5], base[6]):
            errors.append(f"{row[0]}/{row[1]}: size {row[5]}x{row[6]} != first run "
                          f"{base[5]}x{base[6]}")
        if args.max_luma_delta is not None:
            delta = abs(row[3] - base_luma)
            if delta > args.max_luma_delta:
                threshold_failures.append(
                    f"{row[0]}/{row[1]}: luma delta {delta:.3f} > {args.max_luma_delta:g}")

    print(f"{'run':16} {'file':18} {'mean R':>7} {'G':>7} {'B':>7} {'luma':>7} {'vs first':>9} {'lit%':>6}")
    for run, t, rgb, luma, cov, _w, _h in rows:
        rel = (luma / base_luma - 1.0) * 100.0 if base_luma > 1e-9 else 0.0
        print(f"{run:16} {t:18} {rgb[0]:7.2f} {rgb[1]:7.2f} {rgb[2]:7.2f} {luma:7.2f} "
              f"{rel:8.1f}% {cov:5.1f}%")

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