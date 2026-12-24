#!/usr/bin/env python3
"""Solve contact-driven weapon grips for Parahuman FP arms via `studio motion grip --rig-glb`.

For each named weapon look from `content/held/looks.json`:
  1. Exports a temporary game-fitted weapon GLB matching `HeldView.Fit(look)` (centred on bounds,
     scaled so max extent == `model.length`, rotated by `HeldFrames.Turn(model.rotation)`), so the
     GLB is in Rift Riders look space (metres, length along -Z).
  2. Runs Asset Studio's contact-driven grip solver (`studio motion grip <fitted.glb> --rig-glb <rig.glb>`)
     directly against the target character's actual skinned hand mesh & skeleton (using native
     `--recipe`, `--stop`, `--handle-axis`, `--pitch`, `--roll`, `--slide`, and `--depth`).
  3. Converts `grip.json` (`handLocal` + `fingerQuaternions`) directly into a
     `Rusty.Engine.FirstPerson.SolvedGrip` JSON (`content/held/grips/<look>-<rig>.json`) using the
     exact `HandFrame.Measure` and `HandKnuckles.Read` formulas from `Rusty.Engine.FirstPerson.HandShapes`.

Usage:
    python3 authoring/tools/held/solve-parahuman-grips.py \
        --rig parahuman-mercenary \
        --looks rift-blade laser-flintlock ember-wand maul coach-gun \
        [--preview-dir /tmp/grip-previews]
"""

from __future__ import annotations

import argparse
import json
import math
import os
import shutil
import struct
import subprocess
import tempfile
from pathlib import Path

import numpy as np

REPO_ROOT = Path(__file__).resolve().parents[3]
ASSET_STUDIO = (REPO_ROOT.parent / "asset-studio").resolve()
LOOKS_JSON = REPO_ROOT / "content" / "held" / "looks.json"
ARMS_JSON = REPO_ROOT / "content" / "held" / "arms.json"

# Native `studio motion grip` parameters per Rift Riders look.
LOOK_GRIP_DEFAULTS: dict[str, dict] = {
    "rift-blade": {
        "recipe": "sword",
        "stop": "guard",
        "handle_axis": "0,0,-1",
        "roll": 0.0,
        "pitch": 0.0,
        "slide": 0.026,
        "depth": 0.0,
        "flip": False,
    },
    "laser-flintlock": {
        "recipe": "pistol-fire",
        "stop": "mid",
        "handle_axis": "",
        "roll": 0.0,
        "pitch": 25.0,
        "slide": 0.0,
        "depth": 0.0,
        "flip": False,
    },
    "ember-wand": {
        "recipe": "staff",
        "stop": "mid",
        "handle_axis": "0,0,-1",
        "roll": 90.0,
        "pitch": 0.0,
        "slide": 0.0,
        "depth": -0.010,
        "flip": False,
    },
    "maul": {
        "recipe": "axe",
        "stop": "mid",
        "handle_axis": "0,0,-1",
        "roll": 90.0,
        "pitch": 0.0,
        "slide": 0.0,
        "depth": -0.008,
        "flip": False,
    },
    "coach-gun": {
        "recipe": "longarm",
        "stop": "butt",
        "handle_axis": "0,0,-1",
        "roll": 105.0,
        "pitch": 30.0,
        "slide": 0.0,
        "depth": 0.0,
        "flip": False,
    },
}


def find_studio() -> str:
    local_bin = ASSET_STUDIO / "bin" / "studio"
    if local_bin.is_file() and os.access(local_bin, os.X_OK):
        return str(local_bin)
    found = shutil.which("studio")
    if found:
        return found
    raise FileNotFoundError("studio CLI not found in ../asset-studio/bin/studio or PATH")


# ---- Quaternion & Rotation Math (xyzw internal, matching Three.js & System.Numerics) ----

def q_norm(q: np.ndarray) -> np.ndarray:
    n = float(np.linalg.norm(q))
    return q / n if n > 1e-12 else np.array([0.0, 0.0, 0.0, 1.0])


def q_mul(a: np.ndarray, b: np.ndarray) -> np.ndarray:
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return np.array([
        aw * bx + ax * bw + ay * bz - az * by,
        aw * by - ax * bz + ay * bw + az * bx,
        aw * bz + ax * by - ay * bx + az * bw,
        aw * bw - ax * bx - ay * by - az * bz,
    ])


def q_inv(q: np.ndarray) -> np.ndarray:
    return np.array([-q[0], -q[1], -q[2], q[3]]) / float(np.dot(q, q))


def q_rot(q: np.ndarray, v: np.ndarray) -> np.ndarray:
    qv = np.array([v[0], v[1], v[2], 0.0])
    return q_mul(q_mul(q, qv), q_inv(q))[:3]


def q_axis_angle(axis: np.ndarray, rad: float) -> np.ndarray:
    a = axis / np.linalg.norm(axis)
    h = 0.5 * rad
    return np.array([a[0] * math.sin(h), a[1] * math.sin(h), a[2] * math.sin(h), math.cos(h)])


def mat3_to_q(R: np.ndarray) -> np.ndarray:
    """Convert 3x3 proper rotation matrix (column vectors: v' = R @ v) to unit quaternion [x,y,z,w]."""
    tr = float(R[0, 0] + R[1, 1] + R[2, 2])
    if tr > 0.0:
        s = math.sqrt(tr + 1.0) * 2.0
        w = 0.25 * s
        x = (R[2, 1] - R[1, 2]) / s
        y = (R[0, 2] - R[2, 0]) / s
        z = (R[1, 0] - R[0, 1]) / s
    elif R[0, 0] > R[1, 1] and R[0, 0] > R[2, 2]:
        s = math.sqrt(1.0 + R[0, 0] - R[1, 1] - R[2, 2]) * 2.0
        w = (R[2, 1] - R[1, 2]) / s
        x = 0.25 * s
        y = (R[0, 1] + R[1, 0]) / s
        z = (R[0, 2] + R[2, 0]) / s
    elif R[1, 1] > R[2, 2]:
        s = math.sqrt(1.0 + R[1, 1] - R[0, 0] - R[2, 2]) * 2.0
        w = (R[0, 2] - R[2, 0]) / s
        x = (R[0, 1] + R[1, 0]) / s
        y = 0.25 * s
        z = (R[1, 2] + R[2, 1]) / s
    else:
        s = math.sqrt(1.0 + R[2, 2] - R[0, 0] - R[1, 1]) * 2.0
        w = (R[1, 0] - R[0, 1]) / s
        x = (R[0, 2] + R[2, 0]) / s
        y = (R[1, 2] + R[2, 1]) / s
        z = 0.25 * s
    return q_norm(np.array([x, y, z, w]))


def held_turn_mat(deg: list[float]) -> np.ndarray:
    """HeldFrames.Turn(x, y, z): yaw about Y, pitch about X, roll about Z (Ry @ Rx @ Rz)."""
    rx, ry, rz = [math.radians(a) for a in deg]
    cx, sx = math.cos(rx), math.sin(rx)
    cy, sy = math.cos(ry), math.sin(ry)
    cz, sz = math.cos(rz), math.sin(rz)
    Rx = np.array([[1, 0, 0], [0, cx, -sx], [0, sx, cx]])
    Ry = np.array([[cy, 0, sy], [0, 1, 0], [-sy, 0, cy]])
    Rz = np.array([[cz, -sz, 0], [sz, cz, 0], [0, 0, 1]])
    return Ry @ Rx @ Rz


def q_to_held_degrees(q: np.ndarray) -> list[float]:
    """Exact port of Rusty.Engine.FirstPerson.HeldFrames.Degrees (Ry @ Rx @ Rz Euler degrees)."""
    x, y, z, w = q_norm(q)
    r02 = 2.0 * (x * z + w * y)
    r10 = 2.0 * (x * y + w * z)
    r11 = 1.0 - 2.0 * (x * x + z * z)
    r12 = 2.0 * (y * z - w * x)
    r22 = 1.0 - 2.0 * (x * x + y * y)
    deg = 180.0 / math.pi
    rx = math.asin(max(-1.0, min(1.0, -r12))) * deg
    ry = math.atan2(r02, r22) * deg
    rz = math.atan2(r10, r11) * deg
    return [round(rx, 1), round(ry, 1), round(rz, 1)]


# ---- GLB Read/Write & Fitting ----

def read_glb(path: Path) -> tuple[dict, bytearray]:
    b = path.read_bytes()
    jlen = struct.unpack("<I", b[12:16])[0]
    g = json.loads(b[20 : 20 + jlen])
    boff = 20 + jlen
    blen = struct.unpack("<I", b[boff : boff + 4])[0]
    bin_data = bytearray(b[boff + 8 : boff + 8 + blen])
    return g, bin_data


def write_glb(path: Path, g: dict, bin_data: bytearray) -> None:
    while len(bin_data) % 4:
        bin_data.append(0)
    g["buffers"][0]["byteLength"] = len(bin_data)
    jbytes = bytearray(json.dumps(g, separators=(",", ":")).encode("utf-8"))
    while len(jbytes) % 4:
        jbytes.append(0x20)
    total = 12 + 8 + len(jbytes) + 8 + len(bin_data)
    path.parent.mkdir(parents=True, exist_ok=True)
    with open(path, "wb") as f:
        f.write(b"glTF")
        f.write(struct.pack("<II", 2, total))
        f.write(struct.pack("<I", len(jbytes)) + b"JSON" + jbytes)
        f.write(struct.pack("<I", len(bin_data)) + b"BIN\x00" + bin_data)


def write_fitted_weapon_glb(
    src_glb: Path, length: float, rotation_deg: list[float], out_glb: Path
) -> None:
    """Bake HeldView.Fit(look) directly into vertex positions/normals so the GLB is in look space (metres)."""
    g, bin_data = read_glb(src_glb)
    pts_all = []
    pos_accs: set[int] = set()
    nrm_accs: set[int] = set()
    for m in g.get("meshes", []):
        for prim in m.get("primitives", []):
            attrs = prim.get("attributes", {})
            if "POSITION" in attrs:
                pos_accs.add(attrs["POSITION"])
            if "NORMAL" in attrs:
                nrm_accs.add(attrs["NORMAL"])

    for acc_idx in pos_accs:
        acc = g["accessors"][acc_idx]
        bv = g["bufferViews"][acc["bufferView"]]
        off = bv.get("byteOffset", 0) + acc.get("byteOffset", 0)
        arr = np.frombuffer(bin_data, dtype=np.float32, count=acc["count"] * 3, offset=off).reshape(-1, 3)
        pts_all.append(arr)
    pts = np.vstack(pts_all)
    bmin, bmax = pts.min(axis=0), pts.max(axis=0)
    ext = bmax - bmin
    ctr = (bmin + bmax) / 2.0
    scale = float(length) / max(1e-4, float(ext.max()))
    R = held_turn_mat(rotation_deg)

    for acc_idx in pos_accs:
        acc = g["accessors"][acc_idx]
        bv = g["bufferViews"][acc["bufferView"]]
        off = bv.get("byteOffset", 0) + acc.get("byteOffset", 0)
        arr = np.frombuffer(bin_data, dtype=np.float32, count=acc["count"] * 3, offset=off).reshape(-1, 3).copy()
        arr = ((arr - ctr) * scale) @ R.T
        arr = arr.astype(np.float32)
        bin_data[off : off + arr.nbytes] = arr.tobytes()
        acc["min"] = [float(x) for x in arr.min(axis=0)]
        acc["max"] = [float(x) for x in arr.max(axis=0)]

    for acc_idx in nrm_accs:
        acc = g["accessors"][acc_idx]
        bv = g["bufferViews"][acc["bufferView"]]
        off = bv.get("byteOffset", 0) + acc.get("byteOffset", 0)
        arr = np.frombuffer(bin_data, dtype=np.float32, count=acc["count"] * 3, offset=off).reshape(-1, 3).copy()
        arr = (arr @ R.T).astype(np.float32)
        norms = np.linalg.norm(arr, axis=1, keepdims=True)
        norms[norms < 1e-8] = 1.0
        arr = arr / norms
        bin_data[off : off + arr.nbytes] = arr.tobytes()

    for nd in g.get("nodes", []):
        nd.pop("matrix", None)
        nd.pop("translation", None)
        nd.pop("rotation", None)
        nd.pop("scale", None)

    write_glb(out_glb, g, bin_data)


# ---- Exact HandFrame & HandKnuckles Conversion (from Rusty.Engine.FirstPerson.HandShapes) ----

def load_rig_skeleton(rig_glb: Path) -> tuple[dict[str, int], dict[int, int], list[np.ndarray], list[np.ndarray]]:
    g, _ = read_glb(rig_glb)
    nodes = g["nodes"]
    by_name = {nd.get("name"): i for i, nd in enumerate(nodes) if nd.get("name")}
    parents: dict[int, int] = {}
    for i, nd in enumerate(nodes):
        for ch in nd.get("children", []):
            parents[ch] = i
    local_t = [np.array(nd.get("translation", [0.0, 0.0, 0.0]), dtype=np.float64) for nd in nodes]
    local_q = [q_norm(np.array(nd.get("rotation", [0.0, 0.0, 0.0, 1.0]), dtype=np.float64)) for nd in nodes]
    return by_name, parents, local_t, local_q


def compute_world_poses(
    parents: dict[int, int], local_t: list[np.ndarray], local_q: list[np.ndarray]
) -> tuple[list[np.ndarray], list[np.ndarray]]:
    n = len(local_t)
    wt: list[np.ndarray | None] = [None] * n
    wq: list[np.ndarray | None] = [None] * n

    def solve(i: int) -> tuple[np.ndarray, np.ndarray]:
        if wt[i] is not None:
            return wt[i], wq[i]  # type: ignore[return-value]
        if i not in parents:
            wt[i], wq[i] = local_t[i].copy(), local_q[i].copy()
        else:
            pt, pq = solve(parents[i])
            wt[i] = pt + q_rot(pq, local_t[i])
            wq[i] = q_norm(q_mul(pq, local_q[i]))
        return wt[i], wq[i]  # type: ignore[return-value]

    for i in range(n):
        solve(i)
    return wt, wq  # type: ignore[return-value]


def measure_hand_frame_h2c(
    by_name: dict[str, int],
    wt: list[np.ndarray],
    wq: list[np.ndarray],
    side: str = "R",
) -> np.ndarray:
    """Returns unit quaternion q_h2c taking a vector/rotation from hand_r bone-local frame into HandFrame."""
    s = "l" if side == "L" else "r"
    h = by_name[f"hand_{s}"]
    ht, hq = wt[h], wq[h]
    hq_inv = q_inv(hq)

    def in_hand(name: str) -> np.ndarray:
        return q_rot(hq_inv, wt[by_name[name]] - ht)

    idx = in_hand(f"index_01_{s}")
    mid = in_hand(f"middle_01_{s}")
    lit = in_hand(f"pinky_01_{s}")
    y = mid / np.linalg.norm(mid)
    across = (idx - lit) if side == "L" else (lit - idx)
    x = across - y * float(np.dot(across, y))
    x = x / np.linalg.norm(x)
    z = np.cross(x, y)
    R_h2c = np.vstack([x, y, z])
    return mat3_to_q(R_h2c)


def wrap_deg(d: float) -> float:
    while d > 180.0:
        d -= 360.0
    while d <= -180.0:
        d += 360.0
    return d


def read_hand_knuckles(
    by_name: dict[str, int],
    wt: list[np.ndarray],
    wq: list[np.ndarray],
    q_h2c: np.ndarray,
    side: str = "R",
) -> dict:
    """Exact port of Rusty.Engine.FirstPerson.HandKnuckles.Read."""
    s = "l" if side == "L" else "r"
    h = by_name[f"hand_{s}"]
    q_canon = q_norm(q_mul(wq[h], q_inv(q_h2c)))
    unturn = q_inv(q_canon)
    deg = 180.0 / math.pi
    side_sign = -1.0 if side == "L" else 1.0

    def bones(names: list[str]) -> list[np.ndarray]:
        i0, i1, i2 = [by_name[n] for n in names]
        a0, a1, a2 = wt[i0], wt[i1], wt[i2]
        t1, t2 = wq[i1], wq[i2]
        d12 = a2 - a1
        along = q_rot(q_inv(t1), d12)
        along = along / np.linalg.norm(along)
        raw = [a1 - a0, d12, q_rot(t2, along)]
        out = []
        for b in raw:
            v = q_rot(unturn, b)
            out.append(v / np.linalg.norm(v))
        return out

    fingers = []
    for fname in ("index", "middle", "ring", "pinky"):
        bs = bones([f"{fname}_01_{s}", f"{fname}_02_{s}", f"{fname}_03_{s}"])
        before = 0.0
        curls = []
        for b in bs:
            pitch = math.atan2(-b[2], b[1]) * deg
            curls.append(wrap_deg(pitch - before))
            before = pitch
        fingers.append(curls)

    tbs = bones([f"thumb_01_{s}", f"thumb_02_{s}", f"thumb_03_{s}"])
    prev_r, prev_sw = 0.0, 0.0
    thumb = []
    for b in tbs:
        rise = math.asin(max(-1.0, min(1.0, float(-b[2])))) * deg
        swing = math.atan2(-b[0], b[1]) * deg * side_sign
        thumb.append([wrap_deg(rise - prev_r), wrap_deg(swing - prev_sw)])
        prev_r, prev_sw = rise, swing

    return {"fingers": fingers, "thumb": thumb}


def convert_to_solved_grip(
    rig_glb: Path,
    grip_json: dict,
    look: dict,
    canonical_pose: dict,
) -> tuple[dict, list[float]]:
    """Convert `studio motion grip --rig-glb` output directly into `Rusty.Engine.FirstPerson.SolvedGrip`.

    Because `studio motion grip` solved directly against `rig_glb`'s exact hand mesh & skeleton,
    `handLocal` and `fingerQuaternions` are already in `rig_glb`'s native bone frames — no
    cross-body retargeting is needed.
    """
    side = grip_json["side"]
    by_r, par_r, lt_r, lq_r = load_rig_skeleton(rig_glb)
    wt_r, wq_r = compute_world_poses(par_r, lt_r, lq_r)
    q_h2c = measure_hand_frame_h2c(by_r, wt_r, wq_r, side=side)

    # Weapon placement in rig_glb's hand_r bone-local space -> HandFrame canonical space.
    hl_pos = np.array(grip_json["handLocal"]["position"], dtype=np.float64)
    hl_q = q_norm(np.array(grip_json["handLocal"]["quaternion"], dtype=np.float64))  # [x,y,z,w]
    gm = np.array(look["grips"]["main"], dtype=np.float64)

    pos_origin_canon = q_rot(q_h2c, hl_pos)
    q_look_canon = q_norm(q_mul(q_h2c, hl_q))
    pos_grip_canon = pos_origin_canon + q_rot(q_look_canon, gm)

    # Apply contact-solved fingerQuaternions directly onto rig_glb and measure HandKnuckles.
    posed_q = [q.copy() for q in lq_r]
    for bname, qxyzw in grip_json.get("fingerQuaternions", {}).items():
        if bname in by_r:
            posed_q[by_r[bname]] = q_norm(np.array(qxyzw, dtype=np.float64))
    wt_p, wq_p = compute_world_poses(par_r, lt_r, posed_q)
    knuckles = read_hand_knuckles(by_r, wt_p, wq_p, q_h2c, side=side)

    # Shape = solved knuckles - canonical ArmDigits.Pose (arms.json hands.pose).
    shape_fingers = [
        [round(wrap_deg(knuckles["fingers"][f][j] - canonical_pose["fingers"][f][j]), 1) for j in range(3)]
        for f in range(4)
    ]
    shape_thumb = [
        [round(wrap_deg(knuckles["thumb"][j][k] - canonical_pose["thumb"][j][k]), 1) for k in range(2)]
        for j in range(3)
    ]

    # SolvedPlacement.Rotation is [w, x, y, z].
    q_wxyz = [
        round(float(q_look_canon[3]), 5),
        round(float(q_look_canon[0]), 5),
        round(float(q_look_canon[1]), 5),
        round(float(q_look_canon[2]), 5),
    ]
    pos_out = [round(float(x), 5) for x in pos_grip_canon]
    hold_deg = q_to_held_degrees(q_inv(q_look_canon))

    return {
        "schema": "rusty-riders.solved-grip/1",
        "source": f"studio motion grip --rig-glb ({grip_json.get('recipe')})",
        "fit": grip_json.get("fit", {}),
        "handMetrics": grip_json.get("handMetrics", {}),
        "object": {
            "in_canonical": {
                "position": pos_out,
                "rotation": q_wxyz,
            }
        },
        "shape": {
            "fingers": shape_fingers,
            "thumb": shape_thumb,
        },
        "knuckles": {
            "fingers": [[round(x, 1) for x in row] for row in knuckles["fingers"]],
            "thumb": [[round(x, 1) for x in row] for row in knuckles["thumb"]],
        },
    }, hold_deg


def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--rig", required=True, help="Rig id (e.g. parahuman-mercenary) or 'all'")
    ap.add_argument("--looks", nargs="+", default=["rift-blade", "laser-flintlock", "ember-wand", "maul", "coach-gun"])
    ap.add_argument("--roll", type=float, default=None, help="Override roll degrees around handle axis")
    ap.add_argument("--pitch", type=float, default=None, help="Override forward pitch tilt degrees")
    ap.add_argument("--slide", type=float, default=None, help="Override slide along handle axis (metres)")
    ap.add_argument("--depth", type=float, default=None, help="Override palm depth offset (metres; negative=deeper)")
    ap.add_argument("--handle-axis", default="", help="Override handle axis x,y,z")
    ap.add_argument("--flip", action="store_true", help="Flip weapon 180 deg around palm normal")
    ap.add_argument("--stop", default="", help="Override stop rule (guard|butt|mid|trigger)")
    ap.add_argument("--preview-dir", default="", help="Optional directory to render Studio hand_r grip previews")
    ap.add_argument("--out-dir", default=str(REPO_ROOT / "content" / "held" / "grips"))
    args = ap.parse_args()

    studio = find_studio()
    rigs = ["parahuman-mercenary", "parahuman-shieldmaiden"] if args.rig in ("all", "both") else [args.rig]
    looks = {l["id"]: l for l in json.loads(LOOKS_JSON.read_text())["looks"]}
    canonical_pose = json.loads(ARMS_JSON.read_text())["hands"]["pose"]
    out_dir = Path(args.out_dir).resolve()
    out_dir.mkdir(parents=True, exist_ok=True)

    with tempfile.TemporaryDirectory() as td:
        td_path = Path(td)
        fitted_cache: dict[str, Path] = {}
        for lid in args.looks:
            look = looks[lid]
            src_glb = REPO_ROOT / "content" / "art" / look["model"]["glb"]
            fitted_glb = td_path / f"{lid}-fitted.glb"
            write_fitted_weapon_glb(src_glb, look["model"]["length"], look["model"]["rotation"], fitted_glb)
            fitted_cache[lid] = fitted_glb

        for rig_id in rigs:
            rig_cfg = json.loads((REPO_ROOT / "content" / "held" / "rigs" / f"{rig_id}.json").read_text())
            rig_glb = (REPO_ROOT / "content" / rig_cfg["model"]).resolve()
            for lid in args.looks:
                look = looks[lid]
                fitted_glb = fitted_cache[lid]
                cfg = dict(LOOK_GRIP_DEFAULTS.get(lid, {"recipe": "sword", "stop": "mid", "handle_axis": "", "roll": 0.0, "pitch": 0.0, "slide": 0.0, "depth": 0.0, "flip": False}))
                roll = args.roll if args.roll is not None else cfg["roll"]
                pitch = args.pitch if args.pitch is not None else cfg["pitch"]
                slide = args.slide if args.slide is not None else cfg["slide"]
                depth = args.depth if args.depth is not None else cfg["depth"]
                handle_axis = args.handle_axis or cfg.get("handle_axis", "")
                flip = args.flip or cfg["flip"]
                stop = args.stop or cfg["stop"]
                pick = ",".join(str(x) for x in look["grips"]["main"])

                grip_out = td_path / f"{lid}-{rig_id}.grip.json"
                spec_out = td_path / f"{lid}-{rig_id}.grip.motion.json"
                cmd = [
                    studio, "motion", "grip", str(fitted_glb),
                    "--rig-glb", str(rig_glb),
                    "--recipe", cfg["recipe"],
                    "--hand", "R",
                    "--stop", stop,
                    "--pick", pick,
                    "--roll", str(roll),
                    "--pitch", str(pitch),
                    "--slide", str(slide),
                    "--depth", str(depth),
                    "--out-grip", str(grip_out),
                    "--out-spec", str(spec_out),
                    "--json",
                ]
                if handle_axis:
                    cmd.extend(["--handle-axis", handle_axis])
                if flip:
                    cmd.append("--flip")

                res = subprocess.run(cmd, capture_output=True, text=True)
                if not res.stdout.strip():
                    raise RuntimeError(f"studio motion grip failed (rc={res.returncode}):\n{res.stderr}")
                report = json.loads(res.stdout)
                if not grip_out.is_file():
                    raise RuntimeError(f"studio motion grip wrote no grip file (rc={res.returncode}): {res.stderr}\n{res.stdout[:400]}")
                grip_json = json.loads(grip_out.read_text())
                solved, hold_deg = convert_to_solved_grip(rig_glb, grip_json, look, canonical_pose)

                dest = out_dir / f"{lid}-{rig_id}.json"
                dest.write_text(json.dumps(solved, indent=2) + "\n")
                fit = grip_json.get("fit", {})
                pos_mm = [round(v * 1000, 1) for v in solved["object"]["in_canonical"]["position"]]
                print(
                    f"{lid:16s} [{rig_id:22s}] score={report['score']:3d} touch={report['touchingCount']}/5 "
                    f"pen={report['maxPenetrationMm']}mm gap={fit.get('palmGapMm')}mm "
                    f"pos_mm={pos_mm} hold={hold_deg} missed={report['missedFingers']}"
                )

                if args.preview_dir:
                    pdir = Path(args.preview_dir).resolve()
                    pdir.mkdir(parents=True, exist_ok=True)
                    pcmd = [
                        studio, "motion", "preview", str(spec_out),
                        "--at", "0", "--views", "front,right,left",
                        "--prop", str(fitted_glb), "--grip", str(grip_out),
                        "--focus", "hand_r", "--surface", "styled",
                        "--out", str(pdir / f"{lid}-{rig_id}.png"), "--json",
                    ]
                    subprocess.run(pcmd, check=True, stdout=subprocess.DEVNULL)


if __name__ == "__main__":
    main()
