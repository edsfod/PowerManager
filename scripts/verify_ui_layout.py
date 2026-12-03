"""Invariant-driven UI layout & interaction test suite for PowerManager.UI (1A + 2A).

Architecture:
  - 1A (Production/Test Separation): injects scripts/ui_layout_audit.js at test time;
    production PowerManager.UI.exe embeds zero mock or test code.
  - 2A (Single Source of Truth): loads real C# UiStateView JSON fixtures produced by
    PowerPolicy + UiStateFormatter (via tests/PowerManager.Tests UiFixtureFactory) and
    serves them over a CDP-injected window.chrome.webview JSON-RPC stub, exercising the
    exact same production code path in app.js as WebView2 (zero mock.js involvement).
  - Window bounds are read directly from src/PowerManager.UI/WindowWidthAnimator.cs.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import re
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any

EDGE_CANDIDATES = [
    Path(r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"),
    Path(r"C:\Program Files\Microsoft\Edge\Application\msedge.exe"),
]

# Standard Win11 non-client frame overhead at 100%/200% logical DPI (16px horizontal border, 39px title+bottom border)
WINFORMS_FRAME_W = 16
WINFORMS_FRAME_H = 39


@dataclass(frozen=True)
class ViewportSpec:
    name: str
    width: int
    height: int
    maximized: bool = False
    expect_toggle_visible: bool = True
    expect_expanded: bool | None = None


def load_window_constants(repo_root: Path) -> dict[str, int]:
    """Read logical window bounds directly from WindowWidthAnimator.cs (single source of truth)."""
    src = (repo_root / "src" / "PowerManager.UI" / "WindowWidthAnimator.cs").read_text(encoding="utf-8")
    names = [
        "CompactLogicalWidth",
        "ExpandedLogicalWidth",
        "DefaultLogicalHeight",
        "MinLogicalWidth",
        "MinLogicalHeight",
    ]
    out: dict[str, int] = {}
    for name in names:
        m = re.search(rf"\b{name}\s*=\s*(\d+)\s*;", src)
        if not m:
            raise RuntimeError(f"Constant {name} not found in WindowWidthAnimator.cs")
        out[name] = int(m.group(1))
    return out


def build_viewports(consts: dict[str, int]) -> list[ViewportSpec]:
    min_w = consts["MinLogicalWidth"] - WINFORMS_FRAME_W
    min_h = consts["MinLogicalHeight"] - WINFORMS_FRAME_H
    compact_w = consts["CompactLogicalWidth"] - WINFORMS_FRAME_W
    default_h = consts["DefaultLogicalHeight"] - WINFORMS_FRAME_H
    expanded_w = consts["ExpandedLogicalWidth"] - WINFORMS_FRAME_W
    return [
        ViewportSpec(f"min-{min_w}x{min_h}", min_w, min_h, maximized=False, expect_toggle_visible=True, expect_expanded=False),
        ViewportSpec(f"compact-{compact_w}x{default_h}", compact_w, default_h, maximized=False, expect_toggle_visible=True, expect_expanded=False),
        ViewportSpec(f"tall-{compact_w}x900", compact_w, 900, maximized=False, expect_toggle_visible=True, expect_expanded=False),
        ViewportSpec(f"wide-920x{default_h}", 920, default_h, maximized=False, expect_toggle_visible=True, expect_expanded=True),
        ViewportSpec(f"expanded-{expanded_w}x{default_h}", expanded_w, default_h, maximized=False, expect_toggle_visible=True, expect_expanded=True),
        ViewportSpec("max-1440x912", 1440, 912, maximized=True, expect_toggle_visible=False, expect_expanded=True),
    ]


def export_csharp_fixtures(repo_root: Path, out_path: Path) -> dict[str, Any]:
    """Run the C# fixture export test (real PowerPolicy + UiStateFormatter) to generate UiStateView JSON."""
    env = os.environ.copy()
    env["PM_EXPORT_UI_FIXTURES"] = str(out_path)
    test_proj = repo_root / "tests" / "PowerManager.Tests" / "PowerManager.Tests.csproj"
    cmd = [
        "dotnet",
        "test",
        str(test_proj),
        "--nologo",
        "--no-build",
        "--filter",
        "FullyQualifiedName~ExportUiFixtures_GeneratesValidRealUiStateViews",
    ]
    proc = subprocess.run(cmd, cwd=str(repo_root), env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if proc.returncode != 0 or not out_path.exists():
        # Retry with build in case caller ran verify_ui_layout.py standalone before dotnet build
        cmd_build = [c for c in cmd if c != "--no-build"]
        proc = subprocess.run(cmd_build, cwd=str(repo_root), env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if proc.returncode != 0 or not out_path.exists():
            raise RuntimeError(f"Failed to export C# UI fixtures:\n{proc.stdout}\n{proc.stderr}")
    return json.loads(out_path.read_text(encoding="utf-8"))


def build_webview_stub_js(fixtures: dict[str, Any]) -> str:
    """Create a minimal window.chrome.webview JSON-RPC stub backed strictly by real C# UiStateView fixtures."""
    fixtures_json = json.dumps(fixtures, ensure_ascii=False)
    return f"""
(() => {{
  const FIXTURES = {fixtures_json};
  let activeKey = 'normal';
  let current = JSON.parse(JSON.stringify(FIXTURES[activeKey]));
  const listeners = new Set();
  const rpcLog = [];

  function emit(msg) {{
    for (const fn of listeners) {{
      try {{ fn({{ data: msg }}); }} catch (_) {{}}
    }}
  }}

  window.chrome = window.chrome || {{}};
  window.chrome.webview = {{
    addEventListener(type, fn) {{
      if (type === 'message' && typeof fn === 'function') listeners.add(fn);
    }},
    removeEventListener(type, fn) {{
      if (type === 'message') listeners.delete(fn);
    }},
    postMessage(req) {{
      if (!req || !req.method) return;
      rpcLog.push({{ method: req.method, params: req.params || null }});
      let result = {{ ok: true }};
      let error = null;
      switch (req.method) {{
        case 'get_state':
          result = JSON.parse(JSON.stringify(current));
          break;
        case 'set_mode': {{
          const mode = req.params && req.params.mode;
          const hours = req.params && req.params.hours;
          if (mode === 'run') {{
            current = JSON.parse(JSON.stringify(FIXTURES['run']));
            if (hours === 0) {{
              current.mode = {{ mode: 'run', hours: 0, until: null, left: null, run_until_utc: null }};
            }} else if (typeof hours === 'number') {{
              current.mode.hours = hours;
            }}
          }} else {{
            current = JSON.parse(JSON.stringify(FIXTURES['normal']));
          }}
          result = {{ ok: true }};
          break;
        }}
        case 'boost': {{
          const target = Number((req.params && req.params.target) || 95);
          const hold = Number((req.params && req.params.hold) || 60);
          const maxh = Number((req.params && req.params.maxh) || 4);
          current = JSON.parse(JSON.stringify(FIXTURES['boost']));
          current.boost.active = true;
          current.boost.target = target;
          current.boost.hold = hold;
          current.boost.maxh = maxh;
          current.boost_prefs = {{ target, hold, maxh }};
          current.battery.band = [target - 5, target];
          current.battery.hw = [target - 5, target];
          result = {{ ok: true }};
          break;
        }}
        case 'cancel_boost':
          current = JSON.parse(JSON.stringify(FIXTURES['normal']));
          result = {{ ok: true }};
          break;
        case 'set_expanded':
          current.rules_expanded = !!(req.params && req.params.expanded);
          result = {{ ok: true }};
          break;
        case 'smoke_ready':
        case 'refresh_ec':
        case 'open_data_dir':
        case 'start_agent':
        case 'close_window':
          result = {{ ok: true }};
          break;
        default:
          error = 'Unknown method: ' + req.method;
      }}
      if (req.id != null) {{
        queueMicrotask(() => emit({{ id: req.id, result, error }}));
      }}
    }}
  }};

  window.__pmTestBridge = {{
    setScenario(name) {{
      if (!FIXTURES[name]) throw new Error('Unknown C# fixture scenario: ' + name);
      activeKey = name;
      const keepExpanded = current.rules_expanded;
      current = JSON.parse(JSON.stringify(FIXTURES[name]));
      current.rules_expanded = keepExpanded;
      emit({{ event: 'power_changed' }});
    }},
    setWindowState(maximized) {{
      emit({{ event: 'window_state', maximized: !!maximized }});
    }},
    clearRpcLog() {{
      rpcLog.length = 0;
    }},
    getRpcLog() {{
      return rpcLog.slice();
    }}
  }};
}})();
"""


def find_edge() -> Path:
    for p in EDGE_CANDIDATES:
        if p.exists():
            return p
    found = shutil.which("msedge")
    if found:
        return Path(found)
    raise FileNotFoundError("Microsoft Edge (msedge.exe) not found.")


class CdpClient:
    """Minimal RFC 6455 WebSocket + CDP client using Python stdlib only."""

    def __init__(self, ws_url: str, timeout: float = 15.0) -> None:
        if not ws_url.startswith("ws://"):
            raise ValueError(f"Unsupported WebSocket URL: {ws_url}")
        rest = ws_url[5:]
        host_port, path = rest.split("/", 1)
        path = "/" + path
        host, port_s = host_port.split(":", 1)
        self._sock = socket.create_connection((host, int(port_s)), timeout=timeout)
        self._sock.settimeout(timeout)
        self._buf = bytearray()
        self._seq = 0

        key = base64.b64encode(os.urandom(16)).decode("ascii")
        req = (
            f"GET {path} HTTP/1.1\r\n"
            f"Host: {host_port}\r\n"
            "Upgrade: websocket\r\n"
            "Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\n"
            "Sec-WebSocket-Version: 13\r\n\r\n"
        )
        self._sock.sendall(req.encode("ascii"))
        header = self._recv_until(b"\r\n\r\n")
        if b"101 " not in header.split(b"\r\n", 1)[0]:
            raise RuntimeError(f"WebSocket handshake failed: {header!r}")
        expected_accept = base64.b64encode(
            hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode("ascii")).digest()
        ).decode("ascii")
        if expected_accept.encode("ascii") not in header:
            raise RuntimeError("WebSocket Sec-WebSocket-Accept mismatch")

    def close(self) -> None:
        try:
            self._sock.close()
        except Exception:
            pass

    def _recv_exact(self, n: int) -> bytes:
        while len(self._buf) < n:
            chunk = self._sock.recv(65536)
            if not chunk:
                raise ConnectionError("CDP WebSocket closed unexpectedly")
            self._buf.extend(chunk)
        out = bytes(self._buf[:n])
        del self._buf[:n]
        return out

    def _recv_until(self, marker: bytes) -> bytes:
        while True:
            idx = self._buf.find(marker)
            if idx != -1:
                end = idx + len(marker)
                out = bytes(self._buf[:end])
                del self._buf[:end]
                return out
            chunk = self._sock.recv(4096)
            if not chunk:
                raise ConnectionError("CDP socket closed during handshake")
            self._buf.extend(chunk)

    def _send_text(self, text: str) -> None:
        payload = text.encode("utf-8")
        mask = os.urandom(4)
        length = len(payload)
        header = bytearray([0x81])
        if length < 126:
            header.append(0x80 | length)
        elif length < 65536:
            header.append(0x80 | 126)
            header.extend(struct.pack("!H", length))
        else:
            header.append(0x80 | 127)
            header.extend(struct.pack("!Q", length))
        header.extend(mask)
        masked = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))
        self._sock.sendall(bytes(header) + masked)

    def _recv_frame(self) -> tuple[int, bytes]:
        while True:
            b1, b2 = self._recv_exact(2)
            fin = (b1 & 0x80) != 0
            opcode = b1 & 0x0F
            masked = (b2 & 0x80) != 0
            length = b2 & 0x7F
            if length == 126:
                length = struct.unpack("!H", self._recv_exact(2))[0]
            elif length == 127:
                length = struct.unpack("!Q", self._recv_exact(8))[0]
            mask = self._recv_exact(4) if masked else b""
            data = self._recv_exact(length)
            if masked:
                data = bytes(b ^ mask[i & 3] for i, b in enumerate(data))
            if opcode == 0x9:
                self._send_pong(data)
                continue
            if not fin:
                chunks = [data]
                while not fin:
                    fb1, fb2 = self._recv_exact(2)
                    fin = (fb1 & 0x80) != 0
                    fl = fb2 & 0x7F
                    if fl == 126:
                        fl = struct.unpack("!H", self._recv_exact(2))[0]
                    elif fl == 127:
                        fl = struct.unpack("!Q", self._recv_exact(8))[0]
                    chunks.append(self._recv_exact(fl))
                data = b"".join(chunks)
            return opcode, data

    def _send_pong(self, payload: bytes) -> None:
        mask = os.urandom(4)
        header = bytearray([0x8A, 0x80 | len(payload)]) + mask
        masked = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))
        self._sock.sendall(bytes(header) + masked)

    def call(self, method: str, params: dict[str, Any] | None = None) -> dict[str, Any]:
        self._seq += 1
        req_id = self._seq
        msg = {"id": req_id, "method": method, "params": params or {}}
        self._send_text(json.dumps(msg))
        while True:
            opcode, data = self._recv_frame()
            if opcode != 0x1:
                continue
            resp = json.loads(data.decode("utf-8"))
            if resp.get("id") == req_id:
                if "error" in resp:
                    raise RuntimeError(f"CDP {method} failed: {resp['error']}")
                return resp.get("result", {})

    def eval_js(self, expr: str, await_promise: bool = True) -> Any:
        res = self.call(
            "Runtime.evaluate",
            {
                "expression": expr,
                "returnByValue": True,
                "awaitPromise": await_promise,
            },
        )
        if "exceptionDetails" in res:
            raise RuntimeError(f"JS exception: {res['exceptionDetails']}")
        return res.get("result", {}).get("value")

    def screenshot_png(self) -> bytes:
        res = self.call("Page.captureScreenshot", {"format": "png"})
        return base64.b64decode(res["data"])


def launch_edge_cdp(edge: Path, profile_dir: Path) -> tuple[subprocess.Popen[bytes], CdpClient]:
    cmd = [
        str(edge),
        "--headless=new",
        "--disable-gpu",
        "--no-first-run",
        "--no-default-browser-check",
        "--disable-extensions",
        "--disable-sync",
        "--inprivate",
        "--remote-debugging-port=0",
        f"--user-data-dir={profile_dir}",
        "--window-size=1280,960",
        "about:blank",
    ]
    proc = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    port_file = profile_dir / "DevToolsActivePort"
    deadline = time.monotonic() + 15.0
    port: int | None = None
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"Headless Edge exited early with code {proc.returncode}")
        if port_file.exists():
            lines = port_file.read_text(encoding="utf-8", errors="replace").splitlines()
            if lines and lines[0].strip().isdigit():
                port = int(lines[0].strip())
                break
        time.sleep(0.05)
    if port is None:
        proc.terminate()
        raise TimeoutError("Timed out waiting for Edge DevToolsActivePort")

    ws_url: str | None = None
    while time.monotonic() < deadline:
        try:
            with urllib.request.urlopen(f"http://127.0.0.1:{port}/json/list", timeout=2) as resp:
                targets = json.loads(resp.read().decode("utf-8"))
            for t in targets:
                if t.get("type") == "page" and t.get("webSocketDebuggerUrl"):
                    ws_url = t["webSocketDebuggerUrl"]
                    break
            if ws_url:
                break
        except Exception:
            pass
        time.sleep(0.05)
    if not ws_url:
        proc.terminate()
        raise TimeoutError("Timed out waiting for CDP page target")

    cdp = CdpClient(ws_url)
    cdp.call("Page.enable")
    cdp.call("Runtime.enable")
    return proc, cdp


def wait_page_ready(cdp: CdpClient) -> None:
    deadline = time.monotonic() + 10.0
    while time.monotonic() < deadline:
        ready = cdp.eval_js(
            "Boolean(window.__pmAuditLayout && window.__pmTestBridge && document.getElementById('pct')?.textContent?.trim() && document.getElementById('mock-bar')?.classList.contains('hidden'))",
            await_promise=False,
        )
        if ready:
            return
        time.sleep(0.05)
    raise TimeoutError("Timed out waiting for PowerManager UI page to render via webview bridge")


def set_viewport(cdp: CdpClient, width: int, height: int, maximized: bool) -> None:
    cdp.call(
        "Emulation.setDeviceMetricsOverride",
        {"width": width, "height": height, "deviceScaleFactor": 1, "mobile": False},
    )
    cdp.eval_js(
        f"""
        (async () => {{
          window.__pmTestBridge.setWindowState({str(maximized).lower()});
          await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
          await Promise.all(document.getAnimations().map(a => a.finished.catch(() => {{}})));
        }})()
        """
    )


def apply_state(cdp: CdpClient, state_name: str) -> None:
    if state_name == "draft":
        script = """
        (async () => {
          window.__pmTestBridge.setScenario('normal');
          await new Promise(r => setTimeout(r, 30));
          const runTile = document.getElementById('t-run');
          if (runTile && !runTile.classList.contains('on') && !runTile.classList.contains('draft')) {
            runTile.click();
          }
          await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
        })()
        """
    else:
        script = f"""
        (async () => {{
          const cancel = document.getElementById('b-run-cancel');
          if (cancel && !document.getElementById('run-actions').classList.contains('hidden')) {{
            cancel.click();
          }}
          window.__pmTestBridge.setScenario({json.dumps(state_name)});
          await new Promise(r => setTimeout(r, 30));
          await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
        }})()
        """
    cdp.eval_js(script)


def run_audit(
    cdp: CdpClient,
    expected_w: int,
    expected_h: int,
    expect_toggle_visible: bool | None = None,
    expect_expanded: bool | None = None,
) -> tuple[bool, dict[str, Any], list[str]]:
    report = cdp.eval_js(
        f"window.__pmAuditLayout({json.dumps({'expectedWidth': expected_w, 'expectedHeight': expected_h})})",
        await_promise=False,
    )
    violations: list[str] = list(report.get("violations", []))
    m = report.get("metrics", {})
    if expect_toggle_visible is not None and m.get("toggleVisible") != expect_toggle_visible:
        violations.append(f"TOGGLE(visible={m.get('toggleVisible')}, expected={expect_toggle_visible})")
    if expect_expanded is not None and m.get("rulesExpanded") != expect_expanded:
        violations.append(f"EXPANDED(actual={m.get('rulesExpanded')}, expected={expect_expanded})")
    return len(violations) == 0, report, violations


def run_interaction_checks(
    cdp: CdpClient,
    compact_vp: ViewportSpec,
    expanded_vp: ViewportSpec,
    failure_dir: Path | None,
) -> list[tuple[str, bool, str]]:
    results: list[tuple[str, bool, str]] = []

    def record(name: str, ok: bool, detail: str) -> None:
        results.append((name, ok, detail))
        if not ok and failure_dir is not None:
            failure_dir.mkdir(parents=True, exist_ok=True)
            (failure_dir / f"{name}.png").write_bytes(cdp.screenshot_png())

    # 1. Click toggle to expand at compact width -> expanded=True, toggle still visible, zero violations
    set_viewport(cdp, compact_vp.width, compact_vp.height, maximized=False)
    apply_state(cdp, "normal")
    cdp.eval_js(
        """
        (async () => {
          document.getElementById('rules-toggle').click();
          await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
          await Promise.all(document.getAnimations().map(a => a.finished.catch(() => {})));
        })()
        """
    )
    ok, _, viols = run_audit(cdp, compact_vp.width, compact_vp.height, expect_toggle_visible=True, expect_expanded=True)
    record("interact-toggle-expand-compact", ok, "; ".join(viols) if viols else f"expanded cleanly at {compact_vp.width}x{compact_vp.height}")

    # 2. Click toggle again to collapse at expanded width -> expanded=False
    set_viewport(cdp, expanded_vp.width, expanded_vp.height, maximized=False)
    apply_state(cdp, "normal")
    cdp.eval_js(
        """
        (async () => {
          document.getElementById('rules-toggle').click();
          await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));
        })()
        """
    )
    ok, _, viols = run_audit(cdp, expanded_vp.width, expanded_vp.height, expect_toggle_visible=True, expect_expanded=False)
    record("interact-toggle-collapse-wide", ok, "; ".join(viols) if viols else f"collapsed cleanly at {expanded_vp.width}x{expanded_vp.height}")
    # Wait past app.js's 650ms click-toggle animation debounce so subsequent resize checks auto-expand cleanly
    time.sleep(0.7)

    # 3. Keep-running draft -> cancel keeps normal mode; draft -> confirm switches to active run mode
    set_viewport(cdp, compact_vp.width, compact_vp.height, maximized=False)
    apply_state(cdp, "normal")
    fsm = cdp.eval_js(
        """
        (async () => {
          const errs = [];
          document.getElementById('t-run').click();
          if (!document.getElementById('t-run').classList.contains('draft')) errs.push('missing draft class');
          if (document.getElementById('run-actions').classList.contains('hidden')) errs.push('run-actions hidden in draft');
          document.getElementById('b-run-cancel').click();
          if (!document.getElementById('t-normal').classList.contains('on')) errs.push('cancel did not restore normal');
          if (!document.getElementById('runbar').classList.contains('hidden')) errs.push('cancel did not hide runbar');

          document.getElementById('t-run').click();
          const chips = Array.from(document.querySelectorAll('#hours .chip'));
          const indef = chips.find(c => c.textContent.includes('直到手动改回'));
          if (!indef) errs.push('indefinite chip missing');
          else {
            indef.click();
            if (!document.getElementById('r-hours').closest('.slider-row').classList.contains('muted-slider')) {
              errs.push('slider not muted for indefinite');
            }
          }
          document.getElementById('b-run-confirm').click();
          await new Promise(r => setTimeout(r, 80));
          if (!document.getElementById('t-run').classList.contains('on')) errs.push('confirm did not activate run');
          if (!document.getElementById('run-actions').classList.contains('hidden')) errs.push('run-actions visible after confirm');
          return errs;
        })()
        """
    )
    _, _, viols = run_audit(cdp, compact_vp.width, compact_vp.height, expect_toggle_visible=True, expect_expanded=False)
    all_errs = list(fsm) + viols
    record("interact-run-draft-fsm", len(all_errs) == 0, "; ".join(all_errs) if all_errs else "draft/cancel/indefinite/confirm OK")

    # 4. Boost submit keeps parameter controls in place, shows active status strip & non-occluding toast
    set_viewport(cdp, compact_vp.width, compact_vp.height, maximized=False)
    apply_state(cdp, "normal")
    boost_errs = cdp.eval_js(
        """
        (async () => {
          const errs = [];
          const beforePctTop = Math.round(document.getElementById('pct').getBoundingClientRect().top);
          const beforeMeterTop = Math.round(document.querySelector('.meter').getBoundingClientRect().top);
          document.getElementById('b-go').click();
          await new Promise(r => setTimeout(r, 80));
          if (document.getElementById('boost-status').classList.contains('hidden')) errs.push('boost-status still hidden');
          if (!document.getElementById('boost-head-idle').classList.contains('hidden')) errs.push('boost-head-idle still visible');
          if (document.getElementById('boost-fields').classList.contains('hidden')) errs.push('boost-fields destroyed on boost');
          if (document.getElementById('b-boost-cancel').classList.contains('hidden')) errs.push('b-boost-cancel hidden');
          if (!document.getElementById('b-boost-update').disabled) errs.push('b-boost-update should start disabled when unchanged');
          if (!document.getElementById('band').classList.contains('boosted')) errs.push('meter band missing boosted class');
          if (!document.getElementById('toast').classList.contains('show')) errs.push('toast not shown after boost submit');
          const afterPctTop = Math.round(document.getElementById('pct').getBoundingClientRect().top);
          const afterMeterTop = Math.round(document.querySelector('.meter').getBoundingClientRect().top);
          if (Math.abs(afterPctTop - beforePctTop) > 12) errs.push(`pct shifted ${afterPctTop - beforePctTop}px on boost`);
          if (Math.abs(afterMeterTop - beforeMeterTop) > 12) errs.push(`meter shifted ${afterMeterTop - beforeMeterTop}px on boost`);
          return errs;
        })()
        """
    )
    _, _, viols = run_audit(cdp, compact_vp.width, compact_vp.height, expect_toggle_visible=True, expect_expanded=False)
    all_errs = list(boost_errs) + viols
    record("interact-boost-submit", len(all_errs) == 0, "; ".join(all_errs) if all_errs else "in-place boost submit + stable layout + non-occluding toast OK")

    # 4b. Active Boost -> in-place adjust sliders/chips draft -> zero IPC before confirm -> discard reverts -> confirm overwrites
    set_viewport(cdp, compact_vp.width, compact_vp.height, maximized=False)
    apply_state(cdp, "boost+slow")
    adjust_errs = cdp.eval_js(
        """
        (async () => {
          const errs = [];
          window.__pmTestBridge.clearRpcLog();
          if (Number(document.getElementById('r-target').value) !== 85) errs.push('r-target not synced to active 85%');
          if (!document.getElementById('b-boost-update').disabled) errs.push('update btn enabled before edit');

          const targetChips = Array.from(document.querySelectorAll('#b-target .chip'));
          const c95 = targetChips.find(c => c.textContent.trim() === '95%');
          const holdChips = Array.from(document.querySelectorAll('#b-hold .chip'));
          const h120 = holdChips.find(c => c.textContent.trim() === '120 分钟');
          if (!c95 || !h120) return ['missing target/hold chips'];
          c95.click();
          h120.click();

          if (!document.getElementById('boost-section').classList.contains('draft')) errs.push('boost-section missing draft class');
          if (document.getElementById('boost-draft-badge').classList.contains('hidden')) errs.push('boost-draft-badge hidden');
          if (document.getElementById('b-boost-discard').classList.contains('hidden')) errs.push('b-boost-discard hidden');
          if (document.getElementById('b-boost-update').disabled) errs.push('b-boost-update still disabled after edit');
          if (window.__pmTestBridge.getRpcLog().filter(r => r.method === 'boost').length !== 0) {
            errs.push('boost IPC fired before confirm');
          }

          // Discard reverts to active 85% / 60m with zero IPC
          document.getElementById('b-boost-discard').click();
          if (Number(document.getElementById('r-target').value) !== 85) errs.push('discard did not reset r-target to 85');
          if (Number(document.getElementById('r-hold').value) !== 60) errs.push('discard did not reset r-hold to 60');
          if (document.getElementById('boost-section').classList.contains('draft')) errs.push('discard did not clear draft');
          if (window.__pmTestBridge.getRpcLog().filter(r => r.method === 'boost').length !== 0) {
            errs.push('boost IPC fired on discard');
          }

          // Edit again and confirm overwrite
          Array.from(document.querySelectorAll('#b-target .chip')).find(c => c.textContent.trim() === '95%').click();
          Array.from(document.querySelectorAll('#b-hold .chip')).find(c => c.textContent.trim() === '120 分钟').click();
          Array.from(document.querySelectorAll('#b-max .chip')).find(c => c.textContent.trim() === '8 小时').click();
          document.getElementById('b-boost-update').click();
          await new Promise(r => setTimeout(r, 80));

          const boostRpcs = window.__pmTestBridge.getRpcLog().filter(r => r.method === 'boost');
          if (boostRpcs.length !== 1) errs.push(`expected 1 boost IPC, got ${boostRpcs.length}`);
          else {
            const p = boostRpcs[0].params || {};
            if (p.target !== 95 || p.hold !== 120 || p.maxh !== 8) {
              errs.push(`unexpected boost params ${JSON.stringify(p)}`);
            }
          }
          if (!document.getElementById('bo-title').textContent.includes('95%')) errs.push('bo-title did not update to 95%');
          if (document.getElementById('boost-section').classList.contains('draft')) errs.push('draft still active after confirm');
          if (!document.getElementById('b-boost-update').disabled) errs.push('update btn not re-disabled after confirm');
          return errs;
        })()
        """
    )
    _, _, viols = run_audit(cdp, compact_vp.width, compact_vp.height, expect_toggle_visible=True, expect_expanded=False)
    all_errs = list(adjust_errs) + viols
    record("interact-boost-adjust-draft", len(all_errs) == 0, "; ".join(all_errs) if all_errs else "in-place boost adjust draft/discard/overwrite OK")

    # 5. Symmetrical Run -> Normal draft confirmation (zero IPC on click/cancel; previews normal rules; confirms cleanly)
    set_viewport(cdp, expanded_vp.width, expanded_vp.height, maximized=False)
    apply_state(cdp, "run")
    norm_draft_errs = cdp.eval_js(
        """
        (async () => {
          const errs = [];
          window.__pmTestBridge.clearRpcLog();
          document.getElementById('t-normal').click();
          if (!document.getElementById('t-normal').classList.contains('draft')) errs.push('t-normal missing draft');
          if (document.getElementById('normal-draft-badge').classList.contains('hidden')) errs.push('normal-draft-badge hidden');
          if (!document.getElementById('runbar-ctrl').classList.contains('hidden')) errs.push('runbar-ctrl should hide in normal draft');
          if (!document.getElementById('rules').textContent.includes('合盖')) errs.push('normal rules preview missing');
          const rpcBeforeCancel = window.__pmTestBridge.getRpcLog().filter(r => r.method === 'set_mode');
          if (rpcBeforeCancel.length !== 0) errs.push('unexpected set_mode IPC before confirm');

          // Cancel via clicking #t-run preserves active run mode with zero IPC
          document.getElementById('t-run').click();
          if (!document.getElementById('t-run').classList.contains('on')) errs.push('clicking t-run did not cancel normal draft');
          if (window.__pmTestBridge.getRpcLog().filter(r => r.method === 'set_mode').length !== 0) {
            errs.push('unexpected set_mode IPC on cancel');
          }

          // Re-enter normal draft and confirm
          document.getElementById('t-normal').click();
          document.getElementById('b-run-confirm').click();
          await new Promise(r => setTimeout(r, 80));
          if (!document.getElementById('t-normal').classList.contains('on')) errs.push('confirm did not switch to normal');
          if (!document.getElementById('runbar').classList.contains('hidden')) errs.push('runbar still visible after normal confirm');
          return errs;
        })()
        """
    )
    _, _, viols = run_audit(cdp, expanded_vp.width, expanded_vp.height, expect_toggle_visible=True, expect_expanded=True)
    all_errs = list(norm_draft_errs) + viols
    record("interact-run-to-normal-draft", len(all_errs) == 0, "; ".join(all_errs) if all_errs else "run->normal draft/cancel/confirm OK")

    # 6. Active Run -> edit hours draft -> cancel preserves hours -> confirm updates
    set_viewport(cdp, compact_vp.width, compact_vp.height, maximized=False)
    apply_state(cdp, "run")
    edit_errs = cdp.eval_js(
        """
        (async () => {
          const errs = [];
          window.__pmTestBridge.clearRpcLog();
          const chips = Array.from(document.querySelectorAll('#hours .chip'));
          const h8 = chips.find(c => c.textContent.trim() === '8 小时');
          if (!h8) return ['8h chip missing'];
          h8.click();
          if (document.getElementById('run-actions').classList.contains('hidden')) errs.push('edit draft actions hidden');
          if (window.__pmTestBridge.getRpcLog().filter(r => r.method === 'set_mode').length !== 0) errs.push('IPC fired before confirm');
          document.getElementById('b-run-cancel').click();
          if (!document.getElementById('run-actions').classList.contains('hidden')) errs.push('cancel did not hide actions');
          document.querySelectorAll('#hours .chip')[2].click();
          document.getElementById('b-run-confirm').click();
          await new Promise(r => setTimeout(r, 80));
          if (!document.getElementById('run-actions').classList.contains('hidden')) errs.push('confirm did not clear edit draft');
          return errs;
        })()
        """
    )
    _, _, viols = run_audit(cdp, compact_vp.width, compact_vp.height, expect_toggle_visible=True, expect_expanded=False)
    all_errs = list(edit_errs) + viols
    record("interact-run-edit-hours-draft", len(all_errs) == 0, "; ".join(all_errs) if all_errs else "run edit-hours draft/cancel/confirm OK")

    # 7. Active Boost -> inline cancel confirmation -> cancel keeps boost -> confirm reverts cleanly with non-occluding toast
    set_viewport(cdp, compact_vp.width, compact_vp.height, maximized=False)
    apply_state(cdp, "boost")
    cancel_boost_errs = cdp.eval_js(
        """
        (async () => {
          const errs = [];
          window.__pmTestBridge.clearRpcLog();
          document.getElementById('b-boost-cancel').click();
          if (document.getElementById('boost-cancel-confirm').classList.contains('hidden')) errs.push('cancel confirm hidden');
          document.getElementById('b-boost-cancel-no').click();
          if (!document.getElementById('boost-cancel-confirm').classList.contains('hidden')) errs.push('cancel-no did not hide confirm');
          if (window.__pmTestBridge.getRpcLog().filter(r => r.method === 'cancel_boost').length !== 0) {
            errs.push('cancel_boost fired before confirm');
          }
          document.getElementById('b-boost-cancel').click();
          document.getElementById('b-boost-cancel-yes').click();
          await new Promise(r => setTimeout(r, 80));
          if (!document.getElementById('boost-status').classList.contains('hidden')) errs.push('boost-status still visible after cancel');
          if (document.getElementById('boost-head-idle').classList.contains('hidden')) errs.push('boost-head-idle hidden after cancel');
          if (document.getElementById('boost-fields').classList.contains('hidden')) errs.push('boost-fields hidden after cancel');
          if (document.getElementById('band').classList.contains('boosted')) errs.push('meter band still has boosted class after cancel');
          return errs;
        })()
        """
    )
    _, _, viols = run_audit(cdp, compact_vp.width, compact_vp.height, expect_toggle_visible=True, expect_expanded=False)
    all_errs = list(cancel_boost_errs) + viols
    record("interact-boost-cancel-confirm", len(all_errs) == 0, "; ".join(all_errs) if all_errs else "boost cancel confirm/abort/revert OK")

    # 8. Offline agent badge & start button visibility
    set_viewport(cdp, compact_vp.width, compact_vp.height, maximized=False)
    apply_state(cdp, "offline")
    offline_errs = cdp.eval_js(
        """
        (() => {
          const errs = [];
          if (!document.getElementById('agent').classList.contains('off')) errs.push('agent pill missing off class');
          if (document.getElementById('agent-start').classList.contains('hidden')) errs.push('agent-start hidden when offline');
          return errs;
        })()
        """,
        await_promise=False,
    )
    _, _, viols = run_audit(cdp, compact_vp.width, compact_vp.height, expect_toggle_visible=True, expect_expanded=False)
    all_errs = list(offline_errs) + viols
    record("interact-offline-agent-start", len(all_errs) == 0, "; ".join(all_errs) if all_errs else "offline badge & start link OK")

    return results


def main() -> int:
    parser = argparse.ArgumentParser(description="Invariant-driven PowerManager UI layout & interaction verifier (1A+2A).")
    parser.add_argument("--fixtures", type=Path, default=None, help="Pre-exported C# UiStateView fixtures JSON.")
    parser.add_argument("--screenshots", type=Path, default=None, help="Save PNG screenshots of key states to this directory.")
    parser.add_argument("--failure-dir", type=Path, default=None, help="Directory to dump PNG screenshots on failures.")
    parser.add_argument("--theme", choices=["both", "dark", "light"], default="both", help="Color theme(s) to audit.")
    args = parser.parse_args()

    root = Path(__file__).resolve().parent.parent
    index_path = root / "src" / "PowerManager.UI" / "web" / "index.html"
    audit_js_path = root / "scripts" / "ui_layout_audit.js"
    for req_path in (index_path, audit_js_path):
        if not req_path.exists():
            print(f"ERROR: {req_path} not found", file=sys.stderr)
            return 1

    viewports = build_viewports(load_window_constants(root))
    min_vp, compact_vp, _, _, expanded_vp, _ = viewports

    failure_dir = args.failure_dir or (root / "var" / "ui-audit-failures")
    if failure_dir.exists():
        shutil.rmtree(failure_dir, ignore_errors=True)

    edge = find_edge()
    audit_js = audit_js_path.read_text(encoding="utf-8")
    themes = ["dark", "light"] if args.theme == "both" else [args.theme]

    total = 0
    failed = 0
    t0 = time.monotonic()

    with tempfile.TemporaryDirectory(prefix="pm-edge-cdp-", ignore_cleanup_errors=True) as tmp_dir:
        tmp_path = Path(tmp_dir)
        if args.fixtures is not None and args.fixtures.exists():
            fixtures = json.loads(args.fixtures.read_text(encoding="utf-8"))
        else:
            fixtures = export_csharp_fixtures(root, tmp_path / "ui-fixtures.json")

        # All C# scenarios + interactive 'draft' state
        states = list(fixtures.keys())
        if "draft" not in states:
            idx = states.index("run") + 1 if "run" in states else len(states)
            states.insert(idx, "draft")

        proc, cdp = launch_edge_cdp(edge, tmp_path / "edge-profile")
        try:
            cdp.call("Page.addScriptToEvaluateOnNewDocument", {"source": audit_js})
            cdp.call("Page.addScriptToEvaluateOnNewDocument", {"source": build_webview_stub_js(fixtures)})
            cdp.call("Page.navigate", {"url": index_path.as_uri()})
            wait_page_ready(cdp)

            screenshot_keys = {
                ("dark", compact_vp.name, "normal"),
                ("dark", compact_vp.name, "run"),
                ("dark", compact_vp.name, "draft"),
                ("dark", compact_vp.name, "boost"),
                ("dark", compact_vp.name, "boost+slow"),
                ("dark", compact_vp.name, "run+forced+boost"),
                ("dark", min_vp.name, "run+forced+boost"),
                ("dark", expanded_vp.name, "boost+slow"),
                ("dark", viewports[-1].name, "normal"),
                ("dark", viewports[-1].name, "boost+slow"),
                ("light", compact_vp.name, "normal"),
                ("light", compact_vp.name, "run"),
                ("light", compact_vp.name, "boost+slow"),
                ("light", viewports[-1].name, "boost+slow"),
            }

            for theme in themes:
                cdp.eval_js(f"document.documentElement.setAttribute('data-theme', {json.dumps(theme)})", await_promise=False)
                theme_colors: dict[str, str] = {}

                for vp in viewports:
                    set_viewport(cdp, vp.width, vp.height, vp.maximized)
                    baseline_main_w: int | None = None
                    baseline_font_px: float | None = None
                    baseline_anchors: dict[str, int] | None = None

                    for st in states:
                        total += 1
                        safe_st = st.replace("+", "_")
                        case_name = f"{theme}__{vp.name}__{safe_st}"
                        apply_state(cdp, st)
                        ok, report, violations = run_audit(
                            cdp,
                            expected_w=vp.width,
                            expected_h=vp.height,
                            expect_toggle_visible=vp.expect_toggle_visible,
                            expect_expanded=vp.expect_expanded,
                        )
                        m = report.get("metrics", {})
                        main_w = int(m.get("mainW", 0))
                        font_px = float(m.get("rootFontPx", 0.0))
                        anchors = m.get("anchors", {})
                        colors = m.get("colors", {})

                        if st == "normal":
                            baseline_main_w = main_w
                            baseline_font_px = font_px
                            baseline_anchors = {k: int(v) for k, v in anchors.items()}
                            if vp.name == compact_vp.name:
                                theme_colors["normalTileBorder"] = colors.get("normalTileBorder", "")
                                theme_colors["dailyBandBorder"] = colors.get("bandBorder", "")
                                theme_colors["pmAcBorder"] = colors.get("pmAcBorder", "")
                                theme_colors["goBtnBg"] = colors.get("goBtnBg", "")
                                theme_colors["dangerBtnBg"] = colors.get("dangerBtnBg", "")
                        else:
                            if baseline_main_w is not None and abs(main_w - baseline_main_w) > 2:
                                violations.append(f"WIDTH_SHIFT(mainW={main_w} vs normal={baseline_main_w})")
                                ok = False
                            if vp.width >= 880 and baseline_font_px is not None and abs(font_px - baseline_font_px) > 0.05:
                                violations.append(f"WIDE_FONT_SHIFT(font={font_px}px vs normal={baseline_font_px}px)")
                                ok = False
                            # Cross-state vertical stability: activating boost must NOT tear or jump upper battery telemetry
                            if st in ("boost", "boost+slow") and baseline_anchors is not None:
                                for key in ("pctTop", "meterTop", "statsTop", "pmTop"):
                                    delta = abs(int(anchors.get(key, 0)) - baseline_anchors.get(key, 0))
                                    if delta > 14:
                                        violations.append(f"BOOST_LAYOUT_SHIFT({key} delta={delta}px > 14px)")
                                        ok = False
                            if vp.name == compact_vp.name:
                                if st == "run":
                                    theme_colors["runTileBorder"] = colors.get("runTileBorder", "")
                                elif st == "boost":
                                    theme_colors["boostedBandBorder"] = colors.get("bandBorder", "")
                                elif st == "forced":
                                    theme_colors["forcedBarBorder"] = colors.get("forcedBarBorder", "")

                        summary = (
                            f"vp={report['viewport']['width']}x{report['viewport']['height']} "
                            f"mainW={main_w} font={font_px}px meterH={m.get('meterHeight')}px "
                            f"gap={m.get('bottomGap')}px maxGap={m.get('maxInternalGap')}px"
                        )
                        if ok:
                            print(f"[OK]   {case_name:40s} {summary}")
                        else:
                            failed += 1
                            print(f"[FAIL] {case_name:40s} {summary} :: {'; '.join(violations[:4])}")
                            if len(violations) > 4:
                                print(f"       (+{len(violations) - 4} more violations)")
                            failure_dir.mkdir(parents=True, exist_ok=True)
                            (failure_dir / f"{case_name}.png").write_bytes(cdp.screenshot_png())

                        if args.screenshots is not None and (theme, vp.name, st) in screenshot_keys:
                            args.screenshots.mkdir(parents=True, exist_ok=True)
                            (args.screenshots / f"{case_name}.png").write_bytes(cdp.screenshot_png())

                # Semantic color role separation assertions for this theme
                total += 1
                color_errs: list[str] = []
                if theme_colors.get("normalTileBorder") == theme_colors.get("runTileBorder"):
                    color_errs.append(f"normal vs run tile border identical ({theme_colors.get('normalTileBorder')})")
                if theme_colors.get("dailyBandBorder") == theme_colors.get("boostedBandBorder"):
                    color_errs.append(f"daily vs boosted meter band identical ({theme_colors.get('dailyBandBorder')})")
                if theme_colors.get("pmAcBorder") == theme_colors.get("goBtnBg"):
                    color_errs.append(f"read-only pm-stat border matches primary CTA ({theme_colors.get('pmAcBorder')})")
                if theme_colors.get("dangerBtnBg") == theme_colors.get("goBtnBg"):
                    color_errs.append(f"danger cancel button matches boost CTA ({theme_colors.get('dangerBtnBg')})")
                if theme_colors.get("forcedBarBorder") == theme_colors.get("runTileBorder"):
                    color_errs.append(f"forced-sleep alert matches keep-running color ({theme_colors.get('forcedBarBorder')})")
                color_case = f"{theme}__semantic-color-roles"
                if not color_errs:
                    print(f"[OK]   {color_case:40s} normal/run/daily/boost/pm/danger distinct")
                else:
                    failed += 1
                    print(f"[FAIL] {color_case:40s} :: {'; '.join(color_errs)}")

            # Run full interaction state machine checks in default dark theme
            cdp.eval_js("document.documentElement.setAttribute('data-theme', 'dark')", await_promise=False)
            for name, ok, detail in run_interaction_checks(cdp, compact_vp, expanded_vp, failure_dir):
                total += 1
                if ok:
                    print(f"[OK]   {name:40s} {detail}")
                else:
                    failed += 1
                    print(f"[FAIL] {name:40s} {detail}")
        finally:
            cdp.close()
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()

    elapsed = time.monotonic() - t0
    if failed:
        print(
            f"FAILED: {failed}/{total} UI invariant checks failed in {elapsed:.2f}s. "
            f"Failure screenshots saved to: {failure_dir}",
            file=sys.stderr,
        )
        return 1

    print(f"OK: All {total}/{total} UI invariant & interaction checks passed in {elapsed:.2f}s.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
