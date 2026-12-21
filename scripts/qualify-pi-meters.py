#!/usr/bin/env python3
"""Exercise the migrated meter bindings in a digest-selected, offline Pi executable."""
import argparse
import concurrent.futures
import json
from pathlib import Path
import queue
import shutil
import subprocess
import tempfile
import threading
import time

from pi_startup_fixture import digest, reap, seed, snapshot

SCRIPTS = Path(__file__).resolve().parent
SOURCE = SCRIPTS.parent / "packages/agent-runtime"
PROFILES = ("alpha", "beta", "disabled")


def stage(target):
    for component in ("runtime", "extensions/cache-meter", "extensions/token-meter"):
        for path in sorted((SOURCE / component).glob("*.ts")):
            seed(target / component / path.name, path.read_text())
    tiers = Path("extensions/token-meter/tiers.json")
    shutil.copyfile(SOURCE / tiers, target / tiers)
    shutil.copyfile(SCRIPTS / "fixtures/pi-meters.ts", target / "meters.ts")
    return snapshot(target)


def launch(binary, root, profile, ready):
    base = root / "app/profiles" / profile
    home, agent = base / "home", base / "agent"
    env = {
        "HOME": str(home), "USERPROFILE": str(home), "TMPDIR": str(base / "tmp"),
        "PATH": "/usr/bin:/bin", "LANG": "en_US.UTF-8", "PI_OFFLINE": "1",
        "PI_CODING_AGENT_DIR": str(agent), "PI_CODING_AGENT_SESSION_DIR": str(agent / "sessions"),
        "FINGERTRAP_PROFILE_ID": profile, "FT_FIXTURE_APP": str(root / "app"),
    }
    args = [str(binary), "--startup-policy", "managed-v1", "--offline", "--no-extensions",
            "--no-skills", "--no-prompt-templates", "--no-themes", "--no-context-files",
            "--no-approve", "--session-dir", str(agent / "sessions"), "--system-prompt", "Synthetic qualification only",
            "--extension", str(root / "selected/meters.ts"), "--mode", "rpc"]
    messages = queue.Queue()
    deadline = time.monotonic() + 30
    with tempfile.TemporaryFile() as errors, subprocess.Popen(
            args, cwd=root / "project", env=env, stdin=subprocess.PIPE,
            stdout=subprocess.PIPE, stderr=errors, text=True, start_new_session=True) as child:
        def read():
            for line in child.stdout:
                messages.put(line)
            messages.put(None)

        def expect(kind):
            for _ in range(100):
                line = messages.get(timeout=max(0, deadline - time.monotonic()))
                if not line:
                    raise RuntimeError("unexpected Pi exit")
                event = json.loads(line)
                if event.get("type") == "response" and not event.get("success"):
                    raise RuntimeError(str(event))
                if event.get("type") == kind:
                    return event
            raise RuntimeError("unexpected RPC traffic")

        reader = threading.Thread(target=read, daemon=True)
        reader.start()
        try:
            expect("hello")
            ready.wait(timeout=10)
            for command in ({"type": "set_model", "provider": "fixture", "modelId": profile},
                            {"type": "prompt", "message": "meter check"}):
                child.stdin.write(json.dumps(command) + "\n")
                child.stdin.flush()
                if expect("response").get("command") != command["type"]:
                    raise ValueError("unexpected RPC response")
            message = expect("agent_end")["messages"][-1]
            if (message.get("role") != "assistant" or message.get("stopReason") != "stop"
                    or message.get("provider") != "fixture" or message.get("model") != profile
                    or message.get("content") != [{"type": "text", "text": "fixture-" + profile}]):
                raise ValueError(f"{profile}: missing synthetic assistant turn")
        except (BrokenPipeError, queue.Empty, RuntimeError, ValueError) as error:
            ready.abort()
            raise RuntimeError(f"{profile}: RPC qualification failed") from error
        finally:
            try:
                child.stdin.close()
            finally:
                reap(child)
                reader.join(timeout=2)
        errors.seek(0)
        if errors.read(1):
            raise RuntimeError(f"{profile}: unexpected Pi diagnostics")
        if child.returncode:
            raise RuntimeError("Pi failed to exit cleanly")


def verify(root, profile, count, previous):
    agent = root / "app/profiles" / profile / "agent"
    token = agent / "extensions/token-meter/sessions/root.jsonl"
    cache = agent / "extensions/cache-meter/turns.jsonl"
    expected = set() if profile == "disabled" else {token, cache}
    if set((agent / "extensions").rglob("*.jsonl")) != expected:
        raise ValueError(f"{profile}: unexpected meter output")
    for path in expected:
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
        previous[path] = raw


def qualify(binary):
    with tempfile.TemporaryDirectory(prefix="ft-meter-") as directory:
        root = Path(directory).resolve()
        inventory = stage(root / "selected")
        seed(root / "project/.pi/extensions/ambient.ts",
             'import { writeFileSync } from "node:fs"; writeFileSync("ambient-loaded", "bad")')
        for profile in PROFILES:
            base = root / "app/profiles" / profile
            (base / "tmp").mkdir(parents=True)
            seed(base / "home/.pi/agent/settings.json", "{}")
            seed(base / "agent/settings.json", json.dumps({
                "extensionSettings": {"tokenMeter": {"enabled": profile != "disabled"}}}))
        protected = [root / "project", root / "selected"] + [
            root / "app/profiles" / profile / "home/.pi" for profile in PROFILES]
        before = [snapshot(path) for path in protected]
        previous = {}
        with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:
            for count in (1, 2):
                ready = threading.Barrier(len(PROFILES))
                jobs = [pool.submit(launch, binary, root, profile, ready) for profile in PROFILES]
                for job in jobs:
                    job.result()
                for profile in PROFILES:
                    verify(root, profile, count, previous)
                if before != [snapshot(path) for path in protected]:
                    raise ValueError("unexpected project, extension or operator write")
        return {"binarySha256": digest(binary), "sources": inventory,
                "helperSha256": digest(SCRIPTS / "pi_startup_fixture.py"),
                "qualifierSha256": digest(Path(__file__)), "launchesPerProfile": 2,
                "verifiedRows": {str(path.relative_to(root)): len(raw.splitlines())
                                 for path, raw in sorted(previous.items())},
                "disabledProfileSilent": True, "protectedTreesUnchanged": True,
                "assistantTurns": 2 * len(PROFILES), "passed": True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--binary", required=True, type=Path)
    parser.add_argument("--sha256", required=True)
    args = parser.parse_args()
    binary = args.binary.resolve()
    if binary.name != "pi" or digest(binary) != args.sha256:
        parser.error("expected digest-selected executable named pi")
    print(json.dumps(qualify(binary), indent=2))


if __name__ == "__main__":
    main()
