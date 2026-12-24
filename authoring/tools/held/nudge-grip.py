#!/usr/bin/env python3
"""Inspect and nudge solved weapon grips (`content/held/grips/<look>-<rig>.json`).

All position nudges are in millimetres, rotations in degrees, and finger/thumb
adjustments in degrees. Because `content/held/grips/*.json` are listed as
`RustyEngineLiveContent`, nudges hot-reload immediately into a running `rusty dev`
session.

Examples:
    # Show current grip placement, angles, and finger shape
    python3 authoring/tools/held/nudge-grip.py show rift-blade parahuman-mercenary

    # Pull hilt 12 mm deeper into the palm (+Z) and tighten fingertips +10 deg
    python3 authoring/tools/held/nudge-grip.py nudge rift-blade parahuman-mercenary \\
        --depth 12 --curl 5,8,12

    # Nudge both Parahuman rigs at once and capture a 4-angle close-up inspection sheet
    python3 authoring/tools/held/nudge-grip.py nudge laser-flintlock all \\
        --depth 14 --along 4 --finger index -5,-5,0 \\
        --inspect /tmp/flintlock-check.png

    # Capture a 4-angle close-up inspection sheet against an already-running `rusty dev`
    python3 authoring/tools/held/nudge-grip.py inspect rift-blade parahuman-mercenary \\
        --origin http://127.0.0.1:PORT --out /tmp/sword-check.png
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import math
import os
import re
import subprocess
import sys
import tempfile
import time
import urllib.parse
import urllib.request
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFont

REPO_ROOT = Path(__file__).resolve().parents[3]
GRIPS_DIR = REPO_ROOT / "content" / "held" / "grips"
LOOKS_JSON = REPO_ROOT / "content" / "held" / "looks.json"
PROPS_FILE = REPO_ROOT / "Directory.Build.props"

PARAHUMAN_RIGS = ("parahuman-mercenary", "parahuman-shieldmaiden")
FINGER_NAMES = ("index", "middle", "ring", "pinky")

# Map look id -> (slot_index | None, motion_action_id) for headless inspection.
LOOK_EQUIP: dict[str, tuple[int | None, str]] = {
    "laser-flintlock": (0, "flintlock-shot"),
    "rift-blade": (1, "blade-slash"),
    "ember-wand": (None, "ember-bolt"),
    "coach-gun": (None, "coach-gun-blast"),
    "maul": (None, "maul-smash"),
}


def load_spg():
    spec = importlib.util.spec_from_file_location("spg", Path(__file__).parent / "solve-parahuman-grips.py")
    mod = importlib.util.module_from_spec(spec)  # type: ignore[arg-type]
    assert spec and spec.loader
    spec.loader.exec_module(mod)
    return mod


def resolve_rigs(rig_arg: str) -> list[str]:
    if rig_arg in ("all", "both", "parahuman"):
        return list(PARAHUMAN_RIGS)
    return [r.strip() for r in rig_arg.split(",") if r.strip()]


def grip_path(look: str, rig: str) -> Path:
    return GRIPS_DIR / f"{look}-{rig}.json"


def parse_floats(spec: str, count: int, label: str) -> list[float]:
    parts = [p.strip() for p in spec.split(",")]
    if len(parts) != count:
        raise SystemExit(f"{label}: expected {count} comma-separated numbers, got '{spec}'")
    return [float(p) for p in parts]


def q_from_wxyz(wxyz: list[float]) -> np.ndarray:
    w, x, y, z = wxyz
    return np.array([x, y, z, w], dtype=np.float64)


def q_to_wxyz(xyzw: np.ndarray) -> list[float]:
    return [
        round(float(xyzw[3]), 5),
        round(float(xyzw[0]), 5),
        round(float(xyzw[1]), 5),
        round(float(xyzw[2]), 5),
    ]


def show_grip(look: str, rig: str) -> None:
    spg = load_spg()
    p = grip_path(look, rig)
    if not p.is_file():
        raise SystemExit(f"No solved grip at {p}")
    data = json.loads(p.read_text())
    pos = data["object"]["in_canonical"]["position"]
    q_lc = spg.q_norm(q_from_wxyz(data["object"]["in_canonical"]["rotation"]))
    hold_deg = spg.q_to_held_degrees(spg.q_inv(q_lc))
    lz = spg.q_rot(q_lc, np.array([0.0, 0.0, -1.0]))
    ly = spg.q_rot(q_lc, np.array([0.0, 1.0, 0.0]))
    lx = spg.q_rot(q_lc, np.array([1.0, 0.0, 0.0]))
    print(f"=== {p.relative_to(REPO_ROOT)} ===")
    print(f"  pos (HandFrame mm): across(X)={pos[0]*1000:+.1f}  along(Y)={pos[1]*1000:+.1f}  depth(Z)={pos[2]*1000:+.1f}")
    print(f"  hold Euler (deg):   {hold_deg}")
    print(f"  look -Z (fwd):      {[round(float(v), 3) for v in lz]}")
    print(f"  look +Y (up):       {[round(float(v), 3) for v in ly]}")
    print(f"  look +X (right):    {[round(float(v), 3) for v in lx]}")
    print("  shape.fingers:")
    for fn, row in zip(FINGER_NAMES, data["shape"]["fingers"]):
        print(f"    {fn:7s}: {row}")
    print(f"  shape.thumb:        {data['shape']['thumb']}")
    if "nudges" in data:
        print(f"  nudges applied:     {data['nudges']}")


def apply_nudge(look: str, rig: str, args: argparse.Namespace) -> None:
    spg = load_spg()
    p = grip_path(look, rig)
    if not p.is_file():
        raise SystemExit(f"No solved grip at {p}")
    data = json.loads(p.read_text())
    pos = np.array(data["object"]["in_canonical"]["position"], dtype=np.float64)
    q_lc = spg.q_norm(q_from_wxyz(data["object"]["in_canonical"]["rotation"]))

    # 1. Rotation nudges about look axes (pivoting around grips.main, so pos stays fixed!)
    for deg, axis in (
        (args.pitch, np.array([1.0, 0.0, 0.0])),
        (args.yaw, np.array([0.0, 1.0, 0.0])),
        (args.roll, np.array([0.0, 0.0, 1.0])),
    ):
        if abs(deg) > 1e-6:
            q_delta = spg.q_axis_angle(axis, math.radians(deg))
            q_lc = spg.q_norm(spg.q_mul(q_lc, q_delta))

    # 2. HandFrame position nudges (mm -> m)
    pos[0] += args.across / 1000.0
    pos[1] += args.along / 1000.0
    pos[2] += args.depth / 1000.0

    # 3. Slide along weapon length axis (-Z in look space, mapped into HandFrame)
    if abs(args.slide) > 1e-6:
        look_fwd = spg.q_rot(q_lc, np.array([0.0, 0.0, -1.0]))
        pos += look_fwd * (args.slide / 1000.0)

    # 4. Finger & thumb curl nudges (degrees)
    shape_f = [[float(v) for v in row] for row in data["shape"]["fingers"]]
    shape_t = [[float(v) for v in row] for row in data["shape"]["thumb"]]
    if args.curl:
        dc = parse_floats(args.curl, 3, "--curl")
        for f in range(4):
            for j in range(3):
                shape_f[f][j] = round(shape_f[f][j] + dc[j], 1)
    for fspec in args.finger or []:
        fname, vals = fspec
        if fname not in FINGER_NAMES:
            raise SystemExit(f"--finger: unknown finger '{fname}' (use {', '.join(FINGER_NAMES)})")
        fi = FINGER_NAMES.index(fname)
        dc = parse_floats(vals, 3, f"--finger {fname}")
        for j in range(3):
            shape_f[fi][j] = round(shape_f[fi][j] + dc[j], 1)
    if args.thumb_curl:
        tc = parse_floats(args.thumb_curl, 3, "--thumb-curl")
        for j in range(3):
            shape_t[j][0] = round(shape_t[j][0] + tc[j], 1)
    if args.thumb_swing:
        ts = parse_floats(args.thumb_swing, 3, "--thumb-swing")
        for j in range(3):
            shape_t[j][1] = round(shape_t[j][1] + ts[j], 1)

    data["object"]["in_canonical"]["position"] = [round(float(v), 5) for v in pos]
    data["object"]["in_canonical"]["rotation"] = q_to_wxyz(q_lc)
    data["shape"]["fingers"] = shape_f
    data["shape"]["thumb"] = shape_t

    rec = {}
    for k in ("across", "along", "depth", "slide", "pitch", "yaw", "roll"):
        v = getattr(args, k)
        if abs(v) > 1e-6:
            rec[k] = v
    if args.curl:
        rec["curl"] = args.curl
    if args.finger:
        rec["finger"] = args.finger
    if args.thumb_curl:
        rec["thumb_curl"] = args.thumb_curl
    if args.thumb_swing:
        rec["thumb_swing"] = args.thumb_swing
    if rec:
        data.setdefault("nudges", []).append(rec)

    p.write_text(json.dumps(data, indent=2) + "\n")
    hold_deg = spg.q_to_held_degrees(spg.q_inv(q_lc))
    print(
        f"nudged {p.name}: pos_mm=[{pos[0]*1000:+.1f}, {pos[1]*1000:+.1f}, {pos[2]*1000:+.1f}] "
        f"hold={hold_deg}"
    )


def find_live_debug() -> str:
    text = PROPS_FILE.read_text()
    m = re.search(r"<RustyEnginePackageVersion>([^<]+)</RustyEnginePackageVersion>", text)
    if not m:
        raise RuntimeError("Could not parse RustyEnginePackageVersion from Directory.Build.props")
    pair = m.group(1).strip()
    dbg = Path.home() / ".cache" / "rusty-engine" / "pairs" / pair / "runtime-pack" / "bin" / "rusty-live-debug"
    if not dbg.is_file():
        raise FileNotFoundError(f"rusty-live-debug not found at {dbg}")
    return str(dbg)


def find_chromium() -> str:
    cache = Path.home() / ".cache" / "ms-playwright"
    found = sorted(cache.glob("chromium-*/chrome-linux64/chrome"))
    if not found:
        raise FileNotFoundError("Playwright Chromium not found under ~/.cache/ms-playwright")
    return str(found[-1])


def dbg_cmd(dbg: str, origin: str, command: str) -> str:
    res = subprocess.run([dbg, "--origin", origin, "--command", command], capture_output=True, text=True)
    return (res.stdout + res.stderr).strip()


def capture_png(origin: str, out_path: Path, view: str | None = None, width: int = 640, height: int = 480) -> None:
    qs = f"format=png&width={width}&height={height}"
    if view:
        qs = f"view={urllib.parse.quote(view)}&{qs}"
    url = f"{origin}/__rusty/product/runtime/frames/capture?{qs}"
    req = urllib.request.Request(url, headers={"Origin": origin})
    with urllib.request.urlopen(req, timeout=15) as resp:
        raw = resp.read()
    idx = raw.find(b"\x89PNG")
    if idx < 0:
        raise RuntimeError(f"No PNG header returned from {url} (got {len(raw)} bytes)")
    out_path.write_bytes(raw[idx:])


def load_font(sz: int):
    for p in (
        "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
        "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
    ):
        if Path(p).is_file():
            return ImageFont.truetype(p, sz)
    return ImageFont.load_default()


def inspect_grips(looks: list[str], rigs: list[str], out_dir: Path, origin: str | None = None) -> list[Path]:
    dbg = find_live_debug()
    started_instance: str | None = None
    if not origin:
        started_instance = f"grip-inspect-{os.getpid()}"
        res = subprocess.run(
            [
                "rusty", "dev", "start", "--live-debug", "--headless",
                "--chromium", find_chromium(),
                "--instance", started_instance,
                "--label", "grip inspection",
                "--idle-timeout", "30",
            ],
            cwd=REPO_ROOT, capture_output=True, text=True, check=True,
        )
        m = re.search(r'"port":(\d+)', res.stdout + res.stderr)
        if not m:
            raise RuntimeError(f"Could not parse port from rusty dev start:\n{res.stdout}\n{res.stderr}")
        origin = f"http://127.0.0.1:{m.group(1)}"
        time.sleep(3.5)

    out_dir.mkdir(parents=True, exist_ok=True)
    written: list[Path] = []
    try:
        dbg_cmd(dbg, origin, "engine.time.mode manual")
        dbg_cmd(dbg, origin, "engine.inspect.view create gripcam anchor camera")

        with tempfile.TemporaryDirectory() as td:
            td_path = Path(td)
            for rig in rigs:
                dbg_cmd(dbg, origin, "riders.dev.motion.off")
                dbg_cmd(dbg, origin, f"riders.dev.arms.rig {rig}")
                dbg_cmd(dbg, origin, "engine.time.advance 250")

                for look in looks:
                    slot, action = LOOK_EQUIP.get(look, (None, ""))
                    if slot is not None:
                        dbg_cmd(dbg, origin, "riders.dev.motion.off")
                        dbg_cmd(dbg, origin, f"riders.dev.select {slot}")
                        dbg_cmd(dbg, origin, "engine.time.advance 500")
                    else:
                        dbg_cmd(dbg, origin, f"riders.dev.motion {look} {action}")
                        dbg_cmd(dbg, origin, "riders.dev.motion.at 0")
                        dbg_cmd(dbg, origin, "engine.time.advance 500")

                    # Refresh inspection targets so main-grip tracks the current look.
                    dbg_cmd(dbg, origin, "inspect.targets")
                    dbg_cmd(dbg, origin, "engine.time.advance 32")

                    print(f"\n================ {look} on {rig} ================")
                    print(dbg_cmd(dbg, origin, "riders.dev.arms.wrist"))
                    print(dbg_cmd(dbg, origin, "riders.dev.hands.contact"))
                    print(dbg_cmd(dbg, origin, "riders.dev.hands.haft"))

                    # Capture 4 views: FP camera + 3 close-up main-grip inspection angles.
                    views: list[tuple[str, Path]] = []

                    fp_png = td_path / f"{rig}_{look}_fp.png"
                    capture_png(origin, fp_png, view=None, width=640, height=480)
                    views.append(("First-Person View", fp_png))

                    # Side close-up
                    dbg_cmd(dbg, origin, "engine.inspect.view frame gripcam close target main-grip")
                    dbg_cmd(dbg, origin, "engine.inspect.view zoom gripcam 0.55")
                    dbg_cmd(dbg, origin, "engine.time.advance 16")
                    side_png = td_path / f"{rig}_{look}_side.png"
                    capture_png(origin, side_png, view="gripcam", width=640, height=480)
                    views.append(("Close-Up: Side", side_png))

                    # Front / palm-ring close-up (exposes any palm/thumb-web air gap!)
                    dbg_cmd(dbg, origin, "engine.inspect.view frame gripcam front target main-grip")
                    dbg_cmd(dbg, origin, "engine.inspect.view zoom gripcam 0.50")
                    dbg_cmd(dbg, origin, "engine.time.advance 16")
                    front_png = td_path / f"{rig}_{look}_front.png"
                    capture_png(origin, front_png, view="gripcam", width=640, height=480)
                    views.append(("Close-Up: Front / Finger Ring", front_png))

                    # Top / thumb-web close-up
                    dbg_cmd(dbg, origin, "engine.inspect.view frame gripcam top target main-grip")
                    dbg_cmd(dbg, origin, "engine.inspect.view orbit gripcam -35 -20")
                    dbg_cmd(dbg, origin, "engine.inspect.view zoom gripcam 0.50")
                    dbg_cmd(dbg, origin, "engine.time.advance 16")
                    top_png = td_path / f"{rig}_{look}_top.png"
                    capture_png(origin, top_png, view="gripcam", width=640, height=480)
                    views.append(("Close-Up: Top / Thumb Web", top_png))

                    # Compose 2x2 sheet
                    cw, ch = 640, 480
                    pad, hdr, lbl_h = 8, 42, 26
                    W = 2 * cw + 3 * pad
                    H = hdr + 2 * (ch + lbl_h + pad) + pad
                    canvas = Image.new("RGB", (W, H), (18, 20, 26))
                    draw = ImageDraw.Draw(canvas)
                    ft = load_font(20)
                    fl = load_font(16)
                    gp = grip_path(look, rig)
                    pos_str = ""
                    if gp.is_file():
                        pos = json.loads(gp.read_text())["object"]["in_canonical"]["position"]
                        pos_str = f"  |  pos_mm=[{pos[0]*1000:+.1f}, {pos[1]*1000:+.1f}, {pos[2]*1000:+.1f}]"
                    draw.text((pad + 4, 10), f"{look} · {rig}{pos_str}", fill=(235, 240, 250), font=ft)
                    for idx, (label, path) in enumerate(views):
                        r, c = divmod(idx, 2)
                        x = pad + c * (cw + pad)
                        y = hdr + r * (ch + lbl_h + pad)
                        draw.rectangle([x, y, x + cw, y + lbl_h], fill=(32, 36, 46))
                        draw.text((x + 8, y + 4), label, fill=(220, 228, 240), font=fl)
                        im = Image.open(path).convert("RGB").resize((cw, ch), Image.Resampling.LANCZOS)
                        canvas.paste(im, (x, y + lbl_h))

                    sheet_path = out_dir / f"{look}-{rig}-inspect.png"
                    canvas.save(sheet_path)
                    written.append(sheet_path)
                    print(f"saved {sheet_path}")
    finally:
        if started_instance:
            subprocess.run(
                ["rusty", "dev", "stop", "--instance", started_instance],
                cwd=REPO_ROOT, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
            )
    return written


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)

    p_show = sub.add_parser("show", help="Print a solved grip's placement, angles, and finger shape")
    p_show.add_argument("look")
    p_show.add_argument("rig", help="Rig id or 'all' for both Parahuman rigs")

    p_nudge = sub.add_parser("nudge", help="Nudge a solved grip JSON in-place (mm & degrees)")
    p_nudge.add_argument("look")
    p_nudge.add_argument("rig", help="Rig id or 'all' for both Parahuman rigs")
    p_nudge.add_argument("--depth", type=float, default=0.0, help="Palm depth in mm (+Z = deeper into palm/web, -Z = out)")
    p_nudge.add_argument("--along", type=float, default=0.0, help="Along hand in mm (+Y = toward knuckles, -Y = toward wrist)")
    p_nudge.add_argument("--across", type=float, default=0.0, help="Across palm in mm (+X = toward pinky, -X = toward thumb)")
    p_nudge.add_argument("--slide", type=float, default=0.0, help="Slide along weapon -Z axis in mm (+ = forward out of hand)")
    p_nudge.add_argument("--pitch", type=float, default=0.0, help="Pitch around look +X in deg (- = nose down, + = nose up)")
    p_nudge.add_argument("--yaw", type=float, default=0.0, help="Yaw around look +Y in deg")
    p_nudge.add_argument("--roll", type=float, default=0.0, help="Roll around look +Z in deg")
    p_nudge.add_argument("--curl", default="", help="Add mcp,pip,dip degrees to all 4 fingers (e.g. '6,10,14')")
    p_nudge.add_argument("--finger", action="append", nargs=2, metavar=("NAME", "M,P,D"), help="Add mcp,pip,dip deg to one finger")
    p_nudge.add_argument("--thumb-curl", default="", help="Add j0,j1,j2 curl degrees to thumb")
    p_nudge.add_argument("--thumb-swing", default="", help="Add j0,j1,j2 swing degrees to thumb")
    p_nudge.add_argument("--inspect-dir", default="", help="Optional output dir to immediately capture 4-angle close-ups")
    p_nudge.add_argument("--origin", default="", help="Optional running rusty dev origin (http://127.0.0.1:PORT)")

    p_insp = sub.add_parser("inspect", help="Capture 4-angle close-up inspection sheets + haft/contact metrics")
    p_insp.add_argument("looks", nargs="+", help="One or more look ids (e.g. rift-blade laser-flintlock)")
    p_insp.add_argument("--rig", default="parahuman-mercenary", help="Rig id or 'all'")
    p_insp.add_argument("--out-dir", required=True, help="Directory to write inspection PNGs")
    p_insp.add_argument("--origin", default="", help="Optional running rusty dev origin (http://127.0.0.1:PORT)")

    args = ap.parse_args()
    if args.cmd == "show":
        for rig in resolve_rigs(args.rig):
            show_grip(args.look, rig)
    elif args.cmd == "nudge":
        rigs = resolve_rigs(args.rig)
        for rig in rigs:
            apply_nudge(args.look, rig, args)
        if args.inspect_dir:
            inspect_grips([args.look], rigs, Path(args.inspect_dir), origin=args.origin or None)
    elif args.cmd == "inspect":
        inspect_grips(args.looks, resolve_rigs(args.rig), Path(args.out_dir), origin=args.origin or None)


if __name__ == "__main__":
    main()
