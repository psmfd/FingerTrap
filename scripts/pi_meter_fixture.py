"""Shared source staging for direct and sidecar Pi meter tests."""
import json
from pathlib import Path
import re
import shutil

from pi_startup_fixture import seed, snapshot

SCRIPTS = Path(__file__).resolve().parent
SOURCE = SCRIPTS.parent / "packages/agent-runtime"


def stage(target):
    for component in ("runtime", "extensions/cache-meter", "extensions/token-meter"):
        for path in sorted((SOURCE / component).glob("*.ts")):
            seed(target / component / path.name, path.read_text())
    tiers = Path("extensions/token-meter/tiers.json")
    shutil.copyfile(SOURCE / tiers, target / tiers)
    shutil.copyfile(SCRIPTS / "fixtures/pi-meters.ts", target / "meters.ts")
    return snapshot(target)


def verify_logs(agent, profile, counts, previous):
    """Check exact per-session token logs and the profile-wide cache log."""
    if any(not re.fullmatch(r"[a-z0-9][a-z0-9.-]{0,95}", key) for key in counts):
        raise ValueError("invalid meter session ID")
    tokens = agent / "extensions/token-meter/sessions"
    cache = agent / "extensions/cache-meter/turns.jsonl"
    expected = {tokens / (key + ".jsonl"): count for key, count in counts.items()}
    if counts:
        expected[cache] = sum(counts.values())
    if set((agent / "extensions").rglob("*.jsonl")) != set(expected):
        raise ValueError(f"{profile}: unexpected meter output")
    logs = {}
    for path, count in expected.items():
        raw = path.read_bytes()
        if not raw.startswith(previous.get(path, b"")) or not raw.endswith(b"\n"):
            raise ValueError(f"{profile}: incomplete or rewritten meter log")
        rows = [json.loads(line) for line in raw.splitlines()]
        if len(rows) != count:
            raise ValueError(f"{profile}: missing or duplicated records")
        usage = {"model": profile, "provider": "fixture", "input": 11 if profile == "alpha" else 22,
                 "output": 2, "cacheRead": 3, "cacheWrite": 4, "turn": 1}
        if path == cache:
            usage["config"] = profile
        else:
            usage["totalTokens"] = usage["input"] + 9
        if any(any(row.get(k) != v for k, v in usage.items()) for row in rows):
            raise ValueError(f"{profile}: incorrect attribution or usage")
        logs[path] = raw
    return logs
