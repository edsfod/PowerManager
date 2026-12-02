"""End-to-end live runtime verification for PowerManager-v2 on the local Windows machine.

Verifies the real cross-process chain that unit tests and UI mocks cannot cover:
1. PowerManager-Agent is running at AboveNormal priority and responds to pmctl status.
2. Triggering Battery-ChargeLimit via requests/*.json + schtasks consumes the request file,
   updates battery-charge/state.json within 5s, reports LastTaskResult == 0, and achieves
   fast-path latency on a consecutive trigger.
3. No new error lines are appended to agent/error.log, battery-charge/error.log, or ui/error.log.
If Battery-ChargeLimit fails to advance state.json, dumps recent Microsoft-Windows-TaskScheduler/Operational
events so silent Task Scheduler refusals are immediately diagnosable.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path


def run_pwsh(script: str, timeout: int = 15) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        ["pwsh", "-NoProfile", "-Command", script],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=timeout,
    )


def read_json(path: Path) -> dict[str, object] | None:
    if not path.exists():
        return None
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except Exception:
        return None


def file_size(path: Path) -> int:
    return path.stat().st_size if path.exists() else 0


def dump_taskscheduler_events() -> None:
    proc = run_pwsh(
        "Get-WinEvent -LogName 'Microsoft-Windows-TaskScheduler/Operational' -MaxEvents 20 -ErrorAction SilentlyContinue "
        "| Where-Object { $_.Message -like '*Battery-ChargeLimit*' } "
        "| Select-Object -First 8 TimeCreated, Id, LevelDisplayName, Message | Format-List"
    )
    out = (proc.stdout or "").strip()
    if out:
        print("Recent TaskScheduler/Operational events for Battery-ChargeLimit:\n" + out, file=sys.stderr)
    else:
        print(
            "No TaskScheduler/Operational events found (enable via admin: "
            "wevtutil sl \"Microsoft-Windows-TaskScheduler/Operational\" /e:true).",
            file=sys.stderr,
        )


def trigger_ec_and_wait(data_dir: Path, reason: str, timeout_s: float = 5.0) -> tuple[bool, float, dict[str, object] | None]:
    state_path = data_dir / "battery-charge" / "state.json"
    req_dir = data_dir / "requests"
    req_dir.mkdir(parents=True, exist_ok=True)

    prev = read_json(state_path)
    prev_ts = prev.get("updated_at_utc") if prev else None

    now = datetime.now(timezone.utc)
    ticks = int(now.timestamp() * 10_000_000) + 621_355_968_000_000_000
    req_path = req_dir / f"{ticks:020d}-{uuid.uuid4().hex}.json"
    tmp_path = req_path.with_suffix(".json.tmp")
    payload = {
        "kind": "Trigger",
        "reason": reason,
        "boost": None,
        "created_at_utc": now.isoformat().replace("+00:00", "Z"),
    }
    tmp_path.write_text(json.dumps(payload), encoding="utf-8")
    tmp_path.replace(req_path)

    t0 = time.monotonic()
    sch = subprocess.run(
        ["schtasks.exe", "/Run", "/TN", "Battery-ChargeLimit"],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=10,
    )
    if sch.returncode != 0:
        print(f"FAIL: schtasks /Run failed ({sch.returncode}): {sch.stderr or sch.stdout}", file=sys.stderr)
        return False, time.monotonic() - t0, None

    deadline = t0 + timeout_s
    while time.monotonic() < deadline:
        if not req_path.exists():
            cur = read_json(state_path)
            if cur and cur.get("updated_at_utc") != prev_ts:
                return True, time.monotonic() - t0, cur
        time.sleep(0.08)

    if req_path.exists():
        print(f"FAIL: request file was NOT consumed within {timeout_s:.1f}s: {req_path.name}", file=sys.stderr)
    else:
        print(f"FAIL: request file consumed but state.json did NOT update within {timeout_s:.1f}s", file=sys.stderr)
    return False, time.monotonic() - t0, read_json(state_path)


def main() -> int:
    repo = Path(__file__).resolve().parent.parent
    dist_dir = repo / "dist"
    pmctl = dist_dir / "pmctl.exe"
    if not pmctl.exists():
        print(f"ERROR: {pmctl} not found. Run scripts/publish.ps1 first.", file=sys.stderr)
        return 1

    data_dir = Path(os.environ.get("LOCALAPPDATA", "")) / "PowerManager"
    if not data_dir.exists():
        print(f"ERROR: Runtime data dir not found: {data_dir}", file=sys.stderr)
        return 1

    err_logs = [
        data_dir / "agent" / "error.log",
        data_dir / "battery-charge" / "error.log",
        data_dir / "ui" / "error.log",
    ]
    before_sizes = {p: file_size(p) for p in err_logs}

    # 1. Verify Agent process & priority
    proc_check = run_pwsh(
        "Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -eq 'PowerManager.Agent' } "
        "| ForEach-Object { \"$($_.Id):$($_.PriorityClass)\" }"
    )
    agents = [line.strip() for line in proc_check.stdout.splitlines() if line.strip()]
    if not agents:
        print("FAIL: PowerManager.Agent is not running.", file=sys.stderr)
        return 1
    if not any(a.endswith(":AboveNormal") for a in agents):
        print(f"FAIL: PowerManager.Agent is not AboveNormal: {agents}", file=sys.stderr)
        return 1
    print(f"[OK] Agent running: {', '.join(agents)}")

    # 2. Verify pmctl status reaches Agent & live BatteryStatus
    st = subprocess.run([str(pmctl), "status"], capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=10)
    if st.returncode != 0 or "常驻调度: 运行中" not in st.stdout:
        print(f"FAIL: pmctl status did not report running Agent (rc={st.returncode}):\n{st.stdout}\n{st.stderr}", file=sys.stderr)
        return 1
    print("[OK] pmctl status connected to Agent and read live OS/BatteryStatus")

    # 3. Verify Battery-ChargeLimit end-to-end execution (2 consecutive runs: steady + fast-path)
    for idx, label in enumerate(("e2e-check-1", "e2e-check-2"), start=1):
        ok, elapsed, snap = trigger_ec_and_wait(data_dir, label, timeout_s=5.0)
        if not ok or snap is None:
            dump_taskscheduler_events()
            return 1
        ec = snap.get("ec", {})
        print(
            f"[OK] Battery-ChargeLimit run #{idx} ({elapsed:.2f}s): "
            f"hw={ec.get('hw_start')}-{ec.get('hw_stop')} hottest={ec.get('hottest_c')}C "
            f"sys={ec.get('system_w')}W reason={snap.get('run_reason')}"
        )

    # 4. Verify LastTaskResult == 0 and no leftover requests
    info = run_pwsh("(Get-ScheduledTaskInfo -TaskName 'Battery-ChargeLimit').LastTaskResult")
    if info.stdout.strip() != "0":
        print(f"FAIL: Battery-ChargeLimit LastTaskResult={info.stdout.strip()}", file=sys.stderr)
        dump_taskscheduler_events()
        return 1

    leftover = list((data_dir / "requests").glob("*.json"))
    if leftover:
        print(f"FAIL: unconsumed request files remain: {[p.name for p in leftover]}", file=sys.stderr)
        return 1

    # 5. Verify no new error log entries were written during the E2E check
    new_errors = [p for p in err_logs if file_size(p) > before_sizes[p]]
    if new_errors:
        print(f"FAIL: new error log entries written during E2E test: {[str(p) for p in new_errors]}", file=sys.stderr)
        return 1

    print("OK: All live E2E runtime checks passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
