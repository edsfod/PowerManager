"""Unified tiered test runner for PowerManager (1A + 2A).

Tiers:
  fast : dotnet build (0 warnings/errors) + dotnet test (xUnit, exporting real C# UI fixtures) + doc traceability
  ui   : fast + UI geometric invariant matrix (verify_ui_layout.py) + real WebView2 --smoke-test with injected layout audit
  full : ui + live local runtime E2E verification (verify_e2e_runtime.py)
"""

from __future__ import annotations

import argparse
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path


def run_step(title: str, cmd: list[str], cwd: Path, env: dict[str, str] | None = None) -> bool:
    print(f"\n=== [{title}] ===")
    print("$ " + " ".join(cmd))
    t0 = time.monotonic()
    proc = subprocess.run(cmd, cwd=str(cwd), env=env)
    elapsed = time.monotonic() - t0
    status = "PASS" if proc.returncode == 0 else f"FAIL (exit={proc.returncode})"
    print(f"--- [{title}] {status} ({elapsed:.2f}s) ---")
    return proc.returncode == 0


def run_webview2_smoke(repo: Path, prefer_dist: bool) -> bool:
    title = "WebView2 Real Host Smoke & Layout Audit"
    print(f"\n=== [{title}] ===")
    dist_ui = repo / "dist" / "PowerManager.UI.exe"
    bin_ui = repo / "src" / "PowerManager.UI" / "bin" / "Debug" / "net10.0-windows10.0.19041.0" / "PowerManager.UI.exe"
    exe = dist_ui if (prefer_dist and dist_ui.exists()) else (bin_ui if bin_ui.exists() else dist_ui)
    if not exe.exists():
        print(f"ERROR: PowerManager.UI.exe not found at {bin_ui} or {dist_ui}", file=sys.stderr)
        return False

    audit_script = repo / "scripts" / "ui_layout_audit.js"
    with tempfile.TemporaryDirectory(prefix="pm-smoke-", ignore_cleanup_errors=True) as tmp_dir:
        tmp_path = Path(tmp_dir)
        cmd = [
            str(exe),
            "--data-dir",
            str(tmp_path),
            "--pipe-name",
            "PowerManager.SmokeTest",
            "--dry-run",
            "--smoke-test",
            "--smoke-audit-script",
            str(audit_script),
        ]
        print("$ " + " ".join(cmd))
        t0 = time.monotonic()
        proc = subprocess.run(cmd, cwd=str(repo), timeout=20)
        elapsed = time.monotonic() - t0
        audit_file = tmp_path / "ui" / "smoke-audit.json"
        if audit_file.exists():
            audit_text = audit_file.read_text(encoding="utf-8", errors="replace").strip()
            if proc.returncode != 0:
                print(f"WebView2 smoke-audit.json:\n{audit_text}", file=sys.stderr)
        elif proc.returncode != 0:
            print("WebView2 smoke test failed before producing smoke-audit.json.", file=sys.stderr)
        status = "PASS" if proc.returncode == 0 else f"FAIL (exit={proc.returncode})"
        print(f"--- [{title}] {status} ({elapsed:.2f}s) ---")
        return proc.returncode == 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Unified tiered test runner for PowerManager.")
    parser.add_argument("--tier", choices=["fast", "ui", "full"], default="ui", help="Verification tier to execute.")
    parser.add_argument("--screenshots", type=Path, default=None, help="Optional directory to save UI key-state PNGs.")
    args = parser.parse_args()

    repo = Path(__file__).resolve().parent.parent
    py = sys.executable

    if not run_step("Build Solution", ["dotnet", "build", "PowerManager.sln", "--nologo", "-v", "minimal"], repo):
        return 1

    with tempfile.TemporaryDirectory(prefix="pm-test-fixtures-") as tmp_dir:
        fixtures_path = Path(tmp_dir) / "ui-fixtures.json"
        test_env = os.environ.copy()
        test_env["PM_EXPORT_UI_FIXTURES"] = str(fixtures_path)

        if not run_step("xUnit Test Suite (+ C# UI Fixture Export)", ["dotnet", "test", "PowerManager.sln", "--nologo", "--no-build"], repo, env=test_env):
            return 1

        if not run_step("Doc Traceability", [py, "scripts/verify_doc_traceability.py"], repo):
            return 1

        if args.tier in ("ui", "full"):
            ui_cmd = [py, "scripts/verify_ui_layout.py", "--fixtures", str(fixtures_path)]
            if args.screenshots is not None:
                ui_cmd.extend(["--screenshots", str(args.screenshots)])
            if not run_step("UI Geometric Invariant Matrix", ui_cmd, repo):
                return 1
            if not run_webview2_smoke(repo, prefer_dist=(args.tier == "full")):
                return 1

    if args.tier == "full":
        if not run_step("Live Runtime E2E", [py, "scripts/verify_e2e_runtime.py"], repo):
            return 1

    print(f"\nALL CHECKS PASSED (tier={args.tier}).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
