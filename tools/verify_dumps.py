#!/usr/bin/env python
"""Automated verification of a RadianceCascadesTML dump.

Reads the diagnostics the mod writes on F6 / auto-dump and answers, mechanically, the
three questions that used to need a pair of human eyes in front of the game:

  1. Is the per-layer G-buffer geometry exact?      (IoU vs vanilla's own layer RT alpha)
  2. Is anything flickering frame to frame?         (per-frame delta of MergedG0 / output)
  3. Is the composite seeing the same G-buffer?     (merged coverage vs the debug views)

The dump resolution is discovered from the data (seq00_L0_wall.png, or a
<layer>_<W>x<H>.raw present in the dump root); nothing is hard-coded. A missing or
wrong-sized required dump, or an incomplete frame sequence, is a FAILURE - it can never
turn into a PASS just because every check was skipped.

Usage:
    python tools/verify_dumps.py [radiance_rts_dir]

Exit code 0 = all checks passed, 1 = at least one failed, 2 = the sample is invalid
(world not loaded), which is still a non-zero exit code.
"""
import glob
import os
import re
import sys

import numpy as np
from PIL import Image

# The harness writes a complete seq00 pass set and seq00..seq11 in/out pairs.
EXPECTED_FRAMES = 12

# (raw layer name, PNG stem, whether a vanilla RGB-alpha .raw companion is required)
# DumpLayerRts emits black/wall/tile/tile2/screen raws but not water; the water companion
# PNG is still a required layer dump and is gated on presence/size. If a water_*.raw file
# is present (e.g. a synthetic fixture), it is compared as well.
LAYERS = (
    ("wall", "seq00_L0_wall", True),
    ("tile2", "seq00_L1_tile2", True),
    ("tile", "seq00_L2_tile", True),
    ("water", "seq00_L3_water", False),
)

RAW_RE = re.compile(r"^(?P<layer>[A-Za-z0-9]+)_(?P<w>\d+)x(?P<h>\d+)\.raw$")


def load_png(path):
    if not os.path.exists(path):
        return None
    try:
        with Image.open(path) as im:
            return np.asarray(im.convert("RGB"))
    except Exception:
        return None


def load_raw_cov(path):
    try:
        a = np.fromfile(path, dtype=np.uint8)
    except Exception:
        return None
    if a.size % 4:
        return None
    return a.reshape(-1, 4)[:, 3]


def coverage(img):
    return (img[:, :, 0] > 0).astype(np.float32)


def find_raw(base, layer):
    """Return (path, width, height) for the layer's raw companion, or (None, None, None).

    This deliberately finds a raw of ANY resolution so a wrong-sized dump is reported as a
    size mismatch instead of being mistaken for a missing file.
    """
    candidates = sorted(glob.glob(os.path.join(base, f"{layer}_*x*.raw")))
    for path in candidates:
        m = RAW_RE.match(os.path.basename(path))
        if m and m.group("layer").lower() == layer.lower():
            return path, int(m.group("w")), int(m.group("h"))
    return None, None, None


def discover_resolution(base, passes, failures):
    """Resolve the dump's real pixel size from the dump itself, never from a constant."""
    # Prefer the layer-0 companion PNG: it is the same backbuffer-sized surface the raws
    # are read from, and it exists whenever the full seq00 pass set was written.
    probe = os.path.join(passes, "seq00_L0_wall.png")
    if os.path.exists(probe):
        img = load_png(probe)
        if img is not None and img.ndim == 3:
            return img.shape[1], img.shape[0]
        failures.append("seq00_L0_wall.png is missing or unreadable as an image")

    # Fallback: any required layer's raw file at whatever resolution the run actually used.
    for layer, _, _ in LAYERS:
        path, w, h = find_raw(base, layer)
        if path is not None:
            return w, h

    failures.append("cannot determine dump resolution: no seq00_L0_wall.png and no "
                    "<layer>_<W>x<H>.raw in the dump root")
    return None, None


def check_layer(base, passes, name, png_stem, raw_required, width, height, failures):
    png_path = os.path.join(passes, png_stem + ".png")
    img = load_png(png_path)
    if img is None:
        failures.append(f"{png_stem}.png is missing or unreadable")
        return
    if img.shape[1] != width or img.shape[0] != height:
        failures.append(f"{png_stem}.png is {img.shape[1]}x{img.shape[0]}, "
                        f"expected {width}x{height}")
        return

    ours = coverage(img).reshape(-1)
    raw_path, rw, rh = find_raw(base, name)
    if raw_path is None:
        if raw_required:
            failures.append(f"{name} raw dump missing (expected {name}_{width}x{height}.raw)")
        else:
            # No vanilla water raw is produced by the current dump path. The layer PNG above
            # is still required and size-checked; do not pretend an unavailable comparison
            # was performed, and do not fail on data the producer cannot emit.
            print(f"  {name:6s} ours={ours.mean() * 100:6.2f}%  "
                  f"(no vanilla {name} raw is emitted by DumpLayerRts; PNG/size gated)")
        return
    if (rw, rh) != (width, height):
        failures.append(f"{name} raw is {rw}x{rh}, expected {width}x{height} "
                        f"({os.path.basename(raw_path)})")
        return

    alpha = load_raw_cov(raw_path)
    if alpha is None or alpha.size != width * height:
        failures.append(f"{name} raw is corrupt or has the wrong byte size "
                        f"({os.path.basename(raw_path)})")
        return

    van = (alpha > 8).astype(np.float32)
    inter = float((ours * van).sum())
    union = float(np.clip(ours + van, 0, 1).sum())
    iou = inter / union if union > 0 else 1.0
    ok = iou >= 0.90
    print(f"  {name:6s} ours={ours.mean() * 100:6.2f}%  vanilla={van.mean() * 100:6.2f}%"
          f"  IoU={iou:.3f}  {'ok' if ok else 'FAIL'}")
    if not ok:
        failures.append(f"{name} geometry IoU {iou:.3f}")


def main():
    base = sys.argv[1] if len(sys.argv) > 1 else os.path.join(
        os.path.expanduser("~"), "Documents", "My Games", "Terraria", "tModLoader",
        "radiance_rts")
    passes = os.path.join(base, "passes")
    if not os.path.isdir(passes):
        print(f"FAIL  no dump directory: {passes}")
        return 1

    failures = []

    # ---- 0. resolve the real resolution, then require every layer dump -----------------
    width, height = discover_resolution(base, passes, failures)
    print("== per-layer geometry ==")
    if width is not None and height is not None:
        print(f"  dump resolution: {width}x{height}")
        for name, png_stem, raw_required in LAYERS:
            check_layer(base, passes, name, png_stem, raw_required, width, height, failures)

    if width is None or height is None:
        print("RESULT: FAIL")
        for f in failures:
            print("  - " + f)
        return 1

    # ---- required frame sequence ---------------------------------------------------
    # A complete sequence is the contract: seq00 is the only frame with the whole pass set,
    # seq01..seq11 carry in/out. Globbing seq*_out.png and silently accepting one frame is
    # exactly how a truncated run used to look healthy. Check this BEFORE the sample-validity
    # early return so a truncated dump is still reported as a failure, not just "invalid".
    frame_indices = []
    frame_size = None
    for i in range(EXPECTED_FRAMES):
        name = f"seq{i:02d}_out.png"
        path = os.path.join(passes, name)
        if not os.path.exists(path):
            if i == EXPECTED_FRAMES - 1:
                failures.append(f"{name} is missing (a complete {EXPECTED_FRAMES}-frame "
                                f"sequence is required)")
            else:
                failures.append(f"{name} is missing")
            continue
        img = load_png(path)
        if img is None:
            failures.append(f"{name} is missing or unreadable as an image")
            continue
        # `*_out.png` is the screen-space composite, not the world-RT-sized layer/merged
        # dump, so it does NOT have to equal width x height. It does have to be consistent
        # across the sequence or frame-to-frame deltas are meaningless.
        size = (img.shape[1], img.shape[0])
        if frame_size is None:
            frame_size = size
        elif size != frame_size:
            failures.append(f"{name} is {size[0]}x{size[1]}, expected "
                            f"{frame_size[0]}x{frame_size[1]} (screen frame size changed)")
            continue
        frame_indices.append(i)

    usable = sorted(frame_indices)
    if len(usable) < 2:
        failures.append(f"only {len(usable)} usable frame(s) for the temporal check "
                        f"(need at least 2)")

    # ---- sample validity -----------------------------------------------------------
    # A dump taken while the world is still loading (or while sitting in a menu) has almost
    # no coverage; measuring "flicker" on it produces huge deltas that mean nothing. Gate it,
    # but never hide a missing-dump failure behind the invalid-sample exit code.
    probe_path = os.path.join(passes, "seq00_merged.png")
    probe = load_png(probe_path)
    if probe is None:
        failures.append("seq00_merged.png is missing or unreadable")
        probe_cov = 0.0
    elif probe.shape[1] != width or probe.shape[0] != height:
        failures.append(f"seq00_merged.png is {probe.shape[1]}x{probe.shape[0]}, "
                        f"expected {width}x{height}")
        probe_cov = 0.0
    else:
        probe_cov = coverage(probe).mean() * 100.0

    if probe_cov < 10.0:
        print(f"== sample validity == seq00 merged coverage {probe_cov:.1f}%")
        if failures:
            print("RESULT: FAIL")
            for f in failures:
                print("  - " + f)
            return 1
        print("RESULT: INVALID SAMPLE (world was not up; dump again once the world is loaded)")
        return 2

    # ---- what the composite was actually writing ------------------------------------
    # *_out.png is only the relit frame while the relight pass is in its normal branch. A
    # non-zero R_Dbg makes the pass write an intermediate buffer instead, and a coverage
    # view is indistinguishable from "the renderer blew up" unless this is checked.
    view_file = os.path.join(passes, "_composite_view.txt")
    if os.path.exists(view_file):
        state = dict(
            line.split("=", 1) for line in
            open(view_file, encoding="utf-8").read().splitlines() if "=" in line
        )
        dbg = state.get("relightDbg", "?")
        print(f"== composite state == relightDbg={dbg} tonemap={state.get('toneMap','?')} "
              f"exposure={state.get('exposure','?')} lightScale={state.get('lightScale','?')}")
        if dbg not in ("0", "?"):
            failures.append(f"`out` is debug view {dbg}, not the relit frame")
    else:
        print("== composite state == note: no _composite_view.txt; run tools/autotest.ps1")

    # ---- 2. temporal stability -----------------------------------------------------
    print("== temporal stability (consecutive frames) ==")
    if len(usable) >= 2:
        prev_m = prev_o = None
        worst_m = worst_o = 0.0
        for i in usable:
            tag = f"seq{i:02d}"
            img = load_png(os.path.join(passes, tag + "_out.png"))
            if img is None:
                failures.append(f"{tag}_out.png became unreadable during the check")
                continue
            o = img.astype(np.int16)
            # seq00's merged frame is required (checked above). Later merged frames are
            # optional, but when they exist they are the only way to tell a capture/merge
            # jump from a composite jump, so use them instead of pretending they are absent.
            if i == 0:
                m = probe.astype(np.int16) if probe is not None else None
            else:
                m_img = load_png(os.path.join(passes, tag + "_merged.png"))
                m = m_img.astype(np.int16) if m_img is not None else None
                if m is not None and (m.shape[1] != width or m.shape[0] != height):
                    failures.append(f"{tag}_merged.png is {m.shape[1]}x{m.shape[0]}, "
                                    f"expected {width}x{height}")
                    m = None
            line = f"  {tag}"
            if prev_o is not None and o.shape == prev_o.shape:
                do = (np.abs(o - prev_o).max(axis=2) > 8).mean() * 100
                worst_o = max(worst_o, do)
                line += f" output_delta={do:5.2f}%"
                if prev_m is not None and m is not None and m.shape == prev_m.shape:
                    d = (np.abs(m - prev_m).max(axis=2) > 16).mean() * 100
                    worst_m = max(worst_m, d)
                    line += f" merged_delta={d:5.2f}%"
                print(line)
            prev_m = m
            prev_o = o
        print(f"  worst merged delta {worst_m:.2f}%   worst output delta {worst_o:.2f}%")
        # A re-rendered layer legitimately changes a little; a whole-field jump does not.
        if worst_m > 5.0:
            failures.append(f"G-buffer jumps {worst_m:.1f}% between frames")
        if worst_o > 5.0:
            failures.append(f"output jumps {worst_o:.1f}% between frames")

    # ---- 3. the composite must see the G-buffer ------------------------------------
    print("== composite input ==")
    m = probe
    o_img = load_png(os.path.join(passes, "seq00_out.png"))
    o = o_img.astype(np.int16) if o_img is not None else None
    if o is None:
        failures.append("seq00_out.png is missing or unusable for the composite check")
    elif m is not None:
        # merged is world-RT sized and out is screen sized; compare their statistics, not
        # their pixel grids.
        mc = coverage(m).mean() * 100
        dark = (o.max(axis=2) < 8).mean() * 100
        print(f"  merged coverage {mc:.2f}%   output fully-dark pixels {dark:.1f}%")
        if mc < 5.0:
            failures.append(f"merged coverage only {mc:.1f}%")

    print()
    if failures:
        print("RESULT: FAIL")
        for f in failures:
            print("  - " + f)
        return 1
    print("RESULT: PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())