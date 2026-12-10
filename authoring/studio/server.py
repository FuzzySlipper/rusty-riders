#!/usr/bin/env python3
"""Rusty Riders plugin sidecar for Asset Studio Hub.

Serves:
  GET  /health
  GET  /plugin.mjs
  GET  /api/playtest/status
  POST /api/playtest/start
  POST /api/playtest/stop
  POST /api/playtest/command
  GET  /api/content/summary
  GET  /api/inspector?path=<repo-relative-path>

Zero external dependencies (Python 3 stdlib only). Managed lazily by Asset Studio.
"""

from __future__ import annotations

import argparse
import http.server
import json
import os
import re
import shutil
import socketserver
import subprocess
import urllib.parse
from pathlib import Path

STUDIO_DIR = Path(__file__).resolve().parent
REPO_ROOT = STUDIO_DIR.parent.parent
CSPROJ_REL = "src/RustyRiders.Game/RustyRiders.Game.csproj"
DEFAULT_INSTANCE = "studio"


def _find_rusty_bin() -> str:
    return shutil.which("rusty") or str(Path.home() / ".local/bin/rusty")


def _find_live_debug_bin() -> str | None:
    env_bin = os.environ.get("RUSTY_LIVE_DEBUG")
    if env_bin and os.access(env_bin, os.X_OK):
        return env_bin
    props = REPO_ROOT / "Directory.Build.props"
    if props.is_file():
        m = re.search(r"<RustyEnginePackageVersion>([^<]+)</RustyEnginePackageVersion>", props.read_text("utf-8"))
        if m:
            candidate = Path.home() / ".cache/rusty-engine/pairs" / m.group(1).strip() / "runtime-pack/bin/rusty-live-debug"
            if candidate.is_file() and os.access(candidate, os.X_OK):
                return str(candidate)
    return shutil.which("rusty-live-debug")


def _run_cmd(args: list[str], timeout: int = 30) -> tuple[int, str, str]:
    try:
        proc = subprocess.run(
            args,
            cwd=str(REPO_ROOT),
            capture_output=True,
            text=True,
            timeout=timeout,
        )
        return proc.returncode, proc.stdout, proc.stderr
    except Exception as exc:
        return 1, "", str(exc)


def _list_repo_sessions() -> list[dict]:
    rusty = _find_rusty_bin()
    rc, out, _ = _run_cmd([rusty, "dev", "list", "--json"], timeout=10)
    if rc != 0 or not out.strip():
        return []
    try:
        raw = json.loads(out)
    except Exception:
        return []
    items = raw if isinstance(raw, list) else raw.get("sessions", []) if isinstance(raw, dict) else []
    repo_csproj = str((REPO_ROOT / CSPROJ_REL).resolve())
    matched = []
    for s in items:
        if not isinstance(s, dict):
            continue
        proj = str(s.get("project") or "")
        if proj and str(Path(proj).resolve()) == repo_csproj:
            matched.append(s)
        elif str(REPO_ROOT) in proj:
            matched.append(s)
    return matched


def _playtest_status() -> dict:
    sessions = _list_repo_sessions()
    studio_sess = next((s for s in sessions if (s.get("instance") or "") == DEFAULT_INSTANCE), None)
    active = studio_sess or (sessions[0] if sessions else None)
    return {
        "running": active is not None,
        "active": active,
        "sessions": sessions,
        "hasLiveDebug": _find_live_debug_bin() is not None,
    }


def _read_json(path: Path) -> object | None:
    try:
        return json.loads(path.read_text("utf-8"))
    except Exception:
        return None


def _content_summary() -> dict:
    content_dir = REPO_ROOT / "content"
    level_cfg = _read_json(content_dir / "level.json") or {}
    gallery = _read_json(content_dir / "gallery.json") or {}

    def list_stems(sub: str) -> list[str]:
        d = content_dir / sub
        if not d.is_dir():
            return []
        return sorted(p.stem for p in d.glob("*.json"))

    enemies_doc = _read_json(content_dir / "enemies/kinds.json")
    enemies = []
    if isinstance(enemies_doc, dict):
        raw_e = enemies_doc.get("kinds") or enemies_doc.get("enemies") or []
        if isinstance(raw_e, list):
            for e in raw_e:
                if isinstance(e, dict):
                    enemies.append({
                        "id": e.get("id") or e.get("name") or "",
                        "name": e.get("displayName") or e.get("name") or e.get("id") or "",
                        "model": e.get("model") or e.get("asset") or "",
                    })
        elif isinstance(raw_e, dict):
            for k, v in sorted(raw_e.items()):
                enemies.append({"id": k, "name": (v.get("name") if isinstance(v, dict) else k) or k})

    items_doc = _read_json(content_dir / "items/items.json")
    items = []
    if isinstance(items_doc, dict):
        raw_i = items_doc.get("items") or []
        if isinstance(raw_i, list):
            for it in raw_i:
                if isinstance(it, dict):
                    items.append({
                        "id": it.get("id") or "",
                        "name": it.get("displayName") or it.get("name") or it.get("id") or "",
                        "kind": it.get("kind") or it.get("slot") or "",
                    })

    looks_doc = _read_json(content_dir / "held/looks.json")
    looks = []
    if isinstance(looks_doc, dict) and isinstance(looks_doc.get("looks"), list):
        for lk in looks_doc["looks"]:
            if isinstance(lk, dict):
                looks.append({
                    "id": lk.get("id") or "",
                    "motion": lk.get("motion") or "",
                    "model": lk.get("model") or lk.get("mesh") or "",
                })

    gallery_rows = []
    if isinstance(gallery, dict) and isinstance(gallery.get("rows"), list):
        for row in gallery["rows"]:
            if isinstance(row, dict):
                gallery_rows.append({
                    "label": row.get("label") or "",
                    "count": len(row.get("exhibits") or []),
                    "exhibits": row.get("exhibits") or [],
                })

    return {
        "level": level_cfg,
        "tilesets": list_stems("levels/tilesets"),
        "shells": list_stems("levels/shells"),
        "kits": list_stems("levels/kits"),
        "galleryRows": gallery_rows,
        "enemies": enemies,
        "items": items,
        "heldLooks": looks,
    }


def _strip_normal_suffix(stem: str) -> str:
    for suf in ("-normal", "_normal", "-rough", "_rough", "-roughness", "_roughness"):
        if stem.lower().endswith(suf) and len(stem) > len(suf):
            return stem[: -len(suf)]
    return stem


def _lookup_sources(rel_path: str) -> tuple[str | None, dict | None, str | None]:
    clean = rel_path.lstrip("/")
    target = (REPO_ROOT / clean).resolve()
    try:
        target.relative_to(REPO_ROOT)
    except ValueError:
        return None, None, None

    fname = target.name
    stem = target.stem
    base_stem = _strip_normal_suffix(stem)
    candidates = [clean, fname, stem, base_stem]

    cur = target.parent if target.is_file() or not target.exists() else target
    while True:
        src_file = cur / "sources.json"
        if src_file.is_file():
            doc = _read_json(src_file)
            rel_src = str(src_file.relative_to(REPO_ROOT)).replace("\\", "/")
            if isinstance(doc, dict):
                about = doc.get("about") if isinstance(doc.get("about"), str) else None
                for key in candidates:
                    if key in doc and isinstance(doc[key], dict):
                        return rel_src, doc[key], about
                # Check list-shaped entries (e.g. "files" / "items" / "assets")
                for list_key in ("files", "items", "assets", "entries"):
                    lst = doc.get(list_key)
                    if isinstance(lst, list):
                        for entry in lst:
                            if not isinstance(entry, dict):
                                continue
                            val = str(entry.get("file") or entry.get("output") or entry.get("path") or entry.get("name") or "")
                            if any(val == c or val.endswith("/" + c) or Path(val).stem == base_stem for c in candidates if c):
                                return rel_src, entry, about
                if about:
                    return rel_src, None, about
        if cur == REPO_ROOT or cur.parent == cur:
            break
        cur = cur.parent
    return None, None, None


def _find_content_references(rel_path: str) -> list[str]:
    clean = rel_path.replace("\\", "/").lstrip("/")
    fname = Path(clean).name
    stem = _strip_normal_suffix(Path(clean).stem)
    needles = [clean]
    if clean.startswith("content/"):
        needles.append(clean[len("content/"):])
    if clean.startswith("content/art/"):
        needles.append(clean[len("content/art/"):])
    if len(stem) >= 4:
        needles.append(stem)
    if fname and len(fname) >= 4:
        needles.append(fname)

    content_dir = REPO_ROOT / "content"
    skip_dirs = {"reports", "placements"}
    refs: list[str] = []
    for root, dirs, files in os.walk(content_dir):
        dirs[:] = [d for d in dirs if d not in skip_dirs and not d.startswith(".")]
        for fn in files:
            if not fn.endswith(".json") or fn in ("sources.json", "unity-import.artifact-set.json", "summary.json"):
                continue
            p = Path(root) / fn
            if p.stat().st_size > 256 * 1024:
                continue
            try:
                text = p.read_text("utf-8", errors="ignore")
            except Exception:
                continue
            if any(n in text for n in needles):
                refs.append(str(p.relative_to(REPO_ROOT)).replace("\\", "/"))
                if len(refs) >= 16:
                    return sorted(refs)
    return sorted(refs)


class RidersPluginHandler(http.server.BaseHTTPRequestHandler):
    def _send_json(self, code: int, payload: object) -> None:
        raw = json.dumps(payload).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def _read_body_json(self) -> dict:
        length = int(self.headers.get("Content-Length") or 0)
        if length <= 0:
            return {}
        raw = self.rfile.read(min(length, 256 * 1024))
        try:
            data = json.loads(raw.decode("utf-8"))
            return data if isinstance(data, dict) else {}
        except Exception:
            return {}

    def do_GET(self) -> None:
        parsed = urllib.parse.urlparse(self.path)
        p = parsed.path

        if p == "/health":
            self._send_json(200, {"ok": True, "project": "rusty-riders"})
            return

        if p == "/plugin.mjs":
            js_path = STUDIO_DIR / "plugin.mjs"
            if not js_path.is_file():
                self._send_json(404, {"error": "plugin.mjs not found"})
                return
            data = js_path.read_bytes()
            self.send_response(200)
            self.send_header("Content-Type", "application/javascript; charset=utf-8")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)
            return

        if p == "/api/playtest/status":
            self._send_json(200, _playtest_status())
            return

        if p == "/api/content/summary":
            self._send_json(200, _content_summary())
            return

        if p == "/api/inspector":
            qs = urllib.parse.parse_qs(parsed.query)
            rel_path = (qs.get("path") or [""])[0]
            src_file, entry, about = _lookup_sources(rel_path) if rel_path else (None, None, None)
            refs = _find_content_references(rel_path) if rel_path else []
            self._send_json(200, {
                "path": rel_path,
                "sourcesFile": src_file,
                "sourceEntry": entry,
                "sourcesAbout": about,
                "references": refs,
            })
            return

        self._send_json(404, {"error": f"not found: {p}"})

    def do_POST(self) -> None:
        parsed = urllib.parse.urlparse(self.path)
        p = parsed.path
        body = self._read_body_json()

        if p == "/api/playtest/start":
            instance = str(body.get("instance") or DEFAULT_INSTANCE).strip() or DEFAULT_INSTANCE
            rusty = _find_rusty_bin()
            args = [
                rusty, "dev", "start",
                "--project", CSPROJ_REL,
                "--bind-host", "0.0.0.0",
                "--port", "0",
                "--allow-ephemeral-port",
                "--output", "stream",
                "--live-debug",
                "--instance", instance,
                "--label", "Asset Studio Playtest",
            ]
            rc, out, err = _run_cmd(args, timeout=180)
            if rc != 0:
                self._send_json(500, {"error": (err or out or "rusty dev start failed").strip()[-1200:]})
                return
            self._send_json(200, {"ok": True, "status": _playtest_status()})
            return

        if p == "/api/playtest/stop":
            instance = str(body.get("instance") or DEFAULT_INSTANCE).strip() or DEFAULT_INSTANCE
            rusty = _find_rusty_bin()
            rc, out, err = _run_cmd([rusty, "dev", "stop", "--project", CSPROJ_REL, "--instance", instance], timeout=30)
            if rc != 0:
                self._send_json(500, {"error": (err or out or "rusty dev stop failed").strip()[-800:]})
                return
            self._send_json(200, {"ok": True, "status": _playtest_status()})
            return

        if p == "/api/playtest/command":
            cmd_text = str(body.get("command") or "").strip()
            if not cmd_text:
                self._send_json(400, {"error": "command is required"})
                return
            dbg = _find_live_debug_bin()
            if not dbg:
                self._send_json(500, {"error": "rusty-live-debug not found (run rusty install)"})
                return
            st = _playtest_status()
            active = st.get("active") or {}
            origin = str(body.get("origin") or "").strip()
            if not origin and active.get("port"):
                origin = f"http://127.0.0.1:{active['port']}"
            elif not origin and active.get("url"):
                origin = str(active["url"]).rstrip("/")
            if not origin:
                self._send_json(409, {"error": "no running rusty-riders playtest session"})
                return
            rc, out, err = _run_cmd([dbg, "--origin", origin, "--command", cmd_text], timeout=20)
            self._send_json(200 if rc == 0 else 500, {
                "ok": rc == 0,
                "command": cmd_text,
                "output": (out or "").strip(),
                "error": (err or "").strip(),
            })
            return

        self._send_json(404, {"error": f"not found: {p}"})

    def log_message(self, fmt: str, *args: object) -> None:
        print(f"[riders-plugin] {fmt % args}", flush=True)


class ReusableTCPServer(socketserver.ThreadingMixIn, socketserver.TCPServer):
    allow_reuse_address = True
    daemon_threads = True


def main() -> None:
    ap = argparse.ArgumentParser(description="Rusty Riders Asset Studio plugin sidecar")
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--host", default="127.0.0.1")
    args = ap.parse_args()
    with ReusableTCPServer((args.host, args.port), RidersPluginHandler) as httpd:
        print(f"[riders-plugin] listening on http://{args.host}:{args.port} (repo={REPO_ROOT})", flush=True)
        httpd.serve_forever()


if __name__ == "__main__":
    main()
