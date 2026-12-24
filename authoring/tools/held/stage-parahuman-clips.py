#!/usr/bin/env python3
"""Stage studio-motion-extracted UAL motion-spec/1 clips for a first-person headless Parahuman.

Takes raw extracted specs (`*.raw.motion.json` from `studio motion extract`) and writes
first-person-staged specs (`*.motion.json`) that:
  1. Keep the torso upright and anchored under the camera (dampening third-person hip drops,
     pelvis tilts/shifts, and extreme spine crouches/twists so shoulders/armor stay out of the lens).
  2. Stage third-person right-arm swings (which start behind the hip in Sword_Idle / Sword_Attack)
     forward into the camera's view while preserving the clip's timing and swing arc.
  3. Hold neutral hand curl (0.25) matching the rig's base `grip` clip so FirstPersonArms
     (`digits: Look`) shapes the fingers around each weapon cleanly.

Usage:
    python3 authoring/tools/held/stage-parahuman-clips.py
"""

import json
from pathlib import Path

CLIPS_DIR = Path(__file__).resolve().parents[2] / "assets" / "held" / "parahuman-clips"
HAND_CURL = 0.25


def set_track(layers: list[dict], track: str, keys: list[list[float]], ease: str = "linear") -> None:
    for layer in layers:
        if layer.get("track") == track:
            layer["keys"] = keys
            layer["mode"] = "set"
            layer["ease"] = ease
            return
    layers.append({"track": track, "mode": "set", "ease": ease, "keys": keys})


def remove_tracks(layers: list[dict], prefixes: tuple[str, ...]) -> list[dict]:
    return [l for l in layers if not any(l.get("track", "").startswith(p) for p in prefixes)]


def transform_track(layers: list[dict], track: str, fn) -> None:
    for layer in layers:
        if layer.get("track") == track:
            layer["keys"] = [[t, round(fn(v), 2)] for t, v in layer["keys"]]
            return


def stage_spec(raw: dict) -> dict:
    spec = json.loads(json.dumps(raw))
    name = spec["name"]
    dur = spec["duration"]
    layers = spec["layers"]

    # Keep legs relaxed/neutral and pelvis anchored upright under camera; remove head/neck motion.
    layers = remove_tracks(
        layers,
        ("body.", "pelvis.", "head.", "L.leg.", "R.leg.", "L.knee.", "R.knee.", "L.ankle.", "R.ankle.", "L.toes.", "R.toes."),
    )
    # Remove raw hand curl/spread so FirstPersonArms shapes fingers cleanly over the base grip pose.
    layers = remove_tracks(layers, ("R.hand.", "L.hand."))
    set_track(layers, "R.hand.curl", [[0.0, HAND_CURL], [dur, HAND_CURL]])
    set_track(layers, "L.hand.curl", [[0.0, HAND_CURL], [dur, HAND_CURL]])

    if name == "ual_sword_idle":
        # Upright torso with gentle breathing; right hand, bracer & blade raised cleanly into lower-right view.
        layers = remove_tracks(layers, ("spine.", "L.arm.", "L.elbow.", "L.forearm.", "L.wrist.", "L.shrug", "L.shoulder."))
        set_track(layers, "spine.bend", [[0.0, 2.0], [dur / 2, 3.2], [dur, 2.0]], ease="inOut")
        set_track(layers, "spine.twist", [[0.0, -3.0], [dur, -3.0]])
        set_track(layers, "R.arm.raise", [[0.0, 62.0], [dur / 2, 64.5], [dur, 62.0]], ease="inOut")
        set_track(layers, "R.arm.direction", [[0.0, 64.0], [dur / 2, 62.0], [dur, 64.0]], ease="inOut")
        set_track(layers, "R.arm.twist", [[0.0, -8.0], [dur, -8.0]])
        set_track(layers, "R.elbow.bend", [[0.0, 74.0], [dur / 2, 77.0], [dur, 74.0]], ease="inOut")
        set_track(layers, "R.forearm.turn", [[0.0, -14.0], [dur, -14.0]])
        set_track(layers, "R.wrist.bend", [[0.0, 0.0], [dur, 0.0]])
        set_track(layers, "R.wrist.tilt", [[0.0, -10.0], [dur, -10.0]])
        # Left arm rests naturally down and out of the camera's lower-left edge.
        set_track(layers, "L.arm.raise", [[0.0, 12.0], [dur, 12.0]])
        set_track(layers, "L.arm.direction", [[0.0, 16.0], [dur, 16.0]])
        set_track(layers, "L.elbow.bend", [[0.0, 22.0], [dur, 22.0]])

    elif name == "ual_sword_attack":
        # Preserve UAL's Sword_Attack timing/arc, staged upright in front of the camera.
        transform_track(layers, "spine.bend", lambda v: max(0.0, min(8.0, (v - 40.0) * 0.2 + 2.0)))
        transform_track(layers, "spine.lean", lambda v: v * 0.2)
        transform_track(layers, "spine.twist", lambda v: max(-12.0, min(12.0, v * 0.25)))
        # Remap R.arm.direction from [-60..135] into [36..118] so windup starts on right of view and cuts across center-left.
        transform_track(layers, "R.arm.direction", lambda v: 36.0 + ((v + 60.0) / 195.0) * 82.0)
        # Keep R.arm.raise inside [56..92] so hand, bracer & blade stay in frame without lifting pauldron into the lens.
        transform_track(layers, "R.arm.raise", lambda v: max(56.0, min(92.0, v * 0.55 + 36.0)))
        transform_track(layers, "R.elbow.bend", lambda v: max(26.0, min(84.0, v * 0.8 + 30.0)))
        # Keep left arm down out of the way.
        layers = remove_tracks(layers, ("L.arm.", "L.elbow.", "L.forearm.", "L.wrist.", "L.shrug", "L.shoulder."))
        set_track(layers, "L.arm.raise", [[0.0, 12.0], [dur, 12.0]])
        set_track(layers, "L.arm.direction", [[0.0, 16.0], [dur, 16.0]])
        set_track(layers, "L.elbow.bend", [[0.0, 22.0], [dur, 22.0]])

    elif name in ("ual_pistol_idle", "ual_pistol_shoot", "ual_pistol_reload"):
        # Pistol clips already face forward; upright spine & lift arm into lower-right FPS framing showing hand + bracer.
        transform_track(layers, "spine.bend", lambda v: max(0.0, min(5.0, (v - 22.0) * 0.4 + 1.5)))
        transform_track(layers, "spine.lean", lambda v: v * 0.2)
        transform_track(layers, "spine.twist", lambda v: max(-8.0, min(8.0, (v + 24.8) * 0.35 - 3.0)))
        # Keep pistol raised so the gloved/bare hand, bracer and grip frame cleanly in the lower-right corner.
        transform_track(layers, "R.arm.raise", lambda v: max(48.0, min(84.0, v + 2.0)))
        transform_track(layers, "R.arm.direction", lambda v: max(48.0, min(96.0, v - 10.0)))
        transform_track(layers, "R.elbow.bend", lambda v: max(30.0, min(100.0, v + 26.0)))
        if name != "ual_pistol_reload":
            # Left arm rests below view except during reload where it meets the pistol.
            layers = remove_tracks(layers, ("L.arm.", "L.elbow.", "L.forearm.", "L.wrist.", "L.shrug", "L.shoulder."))
            set_track(layers, "L.arm.raise", [[0.0, 12.0], [dur, 12.0]])
            set_track(layers, "L.arm.direction", [[0.0, 16.0], [dur, 16.0]])
            set_track(layers, "L.elbow.bend", [[0.0, 22.0], [dur, 22.0]])
        else:
            # Lift left hand slightly so magazine slap clearly reads in view while keeping left pauldron clear.
            transform_track(layers, "L.arm.raise", lambda v: max(22.0, min(72.0, v + 4.0)))

    spec["layers"] = layers
    return spec


def main():
    for raw_path in sorted(CLIPS_DIR.glob("*.raw.motion.json")):
        raw = json.loads(raw_path.read_text())
        staged = stage_spec(raw)
        out_path = raw_path.with_name(raw_path.name.replace(".raw.motion.json", ".motion.json"))
        out_path.write_text(json.dumps(staged, indent=2) + "\n")
        print(f"Wrote {out_path} ({len(staged['layers'])} layers)")


if __name__ == "__main__":
    main()
