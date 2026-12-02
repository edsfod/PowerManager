"""Verify PowerManager UI layout invariants: zero scrollbars, full-height fill, and toggle behavior."""

from __future__ import annotations

import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

EDGE_CANDIDATES = [
    Path(r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"),
    Path(r"C:\Program Files\Microsoft\Edge\Application\msedge.exe"),
]

# (name, win_w, win_h, query, expect_toggle_visible, expect_expanded)
# Note: headless Edge --window-size includes ~97px browser chrome.
CASES: list[tuple[str, int, int, str, bool | None, bool | None]] = [
    ("min-580x640-normal", 580, 737, "preset=normal&hideMockBar=1&audit=1", True, None),
    ("min-580x640-draft", 580, 737, "preset=normal&draft=1&hideMockBar=1&audit=1", True, None),
    ("compact-640x760-normal", 640, 857, "preset=normal&hideMockBar=1&audit=1", True, False),
    ("compact-640x760-draft", 640, 857, "preset=normal&draft=1&hideMockBar=1&audit=1", True, False),
    ("click-toggle-expand", 640, 857, "preset=normal&clickToggle=1&hideMockBar=1&audit=1", True, True),
    ("drag-wide-920x760-auto", 920, 857, "preset=normal&hideMockBar=1&audit=1", True, True),
    ("expanded-960x760-draft", 960, 857, "preset=normal&draft=1&expanded=1&hideMockBar=1&audit=1", True, True),
    ("click-toggle-collapse", 960, 857, "preset=normal&expanded=1&clickToggle=1&hideMockBar=1&audit=1", True, False),
    ("tall-640x900-normal", 640, 997, "preset=normal&hideMockBar=1&audit=1", True, None),
    ("max-1440x912-run", 1440, 1009, "preset=run&expanded=1&maximized=1&hideMockBar=1&audit=1", False, True),
    ("max-1920x1040-draft", 1920, 1137, "preset=normal&draft=1&expanded=1&maximized=1&hideMockBar=1&audit=1", False, True),
]


def find_edge() -> Path:
    for p in EDGE_CANDIDATES:
        if p.exists():
            return p
    found = shutil.which("msedge")
    if found:
        return Path(found)
    raise FileNotFoundError("Microsoft Edge (msedge.exe) not found.")


def check_case(
    edge: Path,
    profile_dir: Path,
    index_uri: str,
    name: str,
    width: int,
    height: int,
    query: str,
    expect_toggle_visible: bool | None,
    expect_expanded: bool | None,
) -> tuple[bool, str]:
    url = f"{index_uri}?{query}"
    cmd = [
        str(edge),
        "--headless=new",
        "--disable-gpu",
        "--no-first-run",
        "--no-default-browser-check",
        "--disable-extensions",
        "--disable-sync",
        "--inprivate",
        f"--user-data-dir={profile_dir}",
        f"--window-size={width},{height}",
        "--virtual-time-budget=2000",
        "--dump-dom",
        url,
    ]
    proc = subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=30)
    if proc.returncode != 0:
        return False, f"{name} ({width}x{height}): Edge exited {proc.returncode}"

    dom = proc.stdout
    m_sh = re.search(r'data-scroll-height="(\d+)"', dom)
    m_ch = re.search(r'data-client-height="(\d+)"', dom)
    m_msh = re.search(r'data-main-scroll-height="(\d+)"', dom)
    m_bb = re.search(r'data-battery-bottom="(\d+)"', dom)
    m_mw = re.search(r'data-main-width="(\d+)"', dom)
    m_cw = re.search(r'data-client-width="(\d+)"', dom)
    m_tv = re.search(r'data-toggle-visible="(true|false)"', dom)
    m_re = re.search(r'data-rules-expanded="(true|false)"', dom)
    if not (m_sh and m_ch and m_msh and m_bb and m_mw and m_cw and m_tv and m_re):
        return False, f"{name} ({width}x{height}): missing layout audit attributes"

    sh, ch, msh, bb = int(m_sh.group(1)), int(m_ch.group(1)), int(m_msh.group(1)), int(m_bb.group(1))
    mw, cw = int(m_mw.group(1)), int(m_cw.group(1))
    toggle_visible = m_tv.group(1) == "true"
    rules_expanded = m_re.group(1) == "true"
    bottom_gap = ch - bb

    errors: list[str] = []
    if sh > ch or msh > ch:
        errors.append(f"OVERFLOW(scroll={sh}, mainScroll={msh} > client={ch})")
    if bottom_gap < 0 or bottom_gap > 28:
        errors.append(f"BOTTOM_GAP({bottom_gap}px not in 0..28)")
    if expect_toggle_visible is not None and toggle_visible != expect_toggle_visible:
        errors.append(f"TOGGLE(visible={toggle_visible}, expected={expect_toggle_visible})")
    if expect_expanded is not None and rules_expanded != expect_expanded:
        errors.append(f"EXPANDED(actual={rules_expanded}, expected={expect_expanded})")

    ok = not errors
    tag = "OK" if ok else "FAIL"
    detail = f"vp={cw}x{ch} mainW={mw} mainScroll={msh}/{ch} bottomGap={bottom_gap}px toggle={toggle_visible} exp={rules_expanded}"
    if errors:
        detail += " :: " + "; ".join(errors)
    return ok, f"[{tag}] {name:24s} {detail}"


def main() -> int:
    root = Path(__file__).resolve().parent.parent
    index_path = root / "src" / "PowerManager.UI" / "web" / "index.html"
    if not index_path.exists():
        print(f"ERROR: {index_path} not found", file=sys.stderr)
        return 1

    edge = find_edge()
    index_uri = index_path.as_uri()
    failed = 0
    with tempfile.TemporaryDirectory(prefix="pm-edge-audit-") as tmp_dir:
        profile_dir = Path(tmp_dir)
        for case in CASES:
            ok, line = check_case(edge, profile_dir, index_uri, *case)
            print(line)
            if not ok:
                failed += 1

    if failed:
        print(f"FAILED: {failed}/{len(CASES)} UI layout checks failed.", file=sys.stderr)
        return 1

    print(f"OK: All {len(CASES)}/{len(CASES)} UI layout checks passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
