"""Run the real Pi receiver against synthetic managed-session fixtures (#280)."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
# Test inputs only. See docs/migration/cf2-profile-session-contract.md.
PI_COMMIT = "410bb77d4e27523030fab96d8f68f99f660eeaf4"
MODEL_VERSION = "1.3.0"
MODEL_SHA256 = "5343e1639bf343bdc3344df3ad6c31c05a50b68bad07ac6bce10890d4b6b8a61"
BROWSER = "FingerTrap.Sidecar.Tests.ManagedSessionBrowserTests"
REQUIRED = {
    'Handoff_RestoresInPiReceiver(profileId: "alpha")',
    'Handoff_RestoresInPiReceiver(profileId: "beta")',
    "CompleteTurn_RebindsAfterCommitWithoutReplay",
    "Continuation_ProcessDeathReleasesLeaseAndPreservesCommittedHistory",
    "NativeIpc_AbortPreservesCommittedTurnAcrossHostRestart",
    "OfflinePane_CrashBeforePublicationDiscardsPendingTurnAndPreservesSibling",
    "OfflinePane_RebindsAfterCommitWithoutReplayOrEarlyAcknowledgement",
    "ReadOnlyRpc_RestartsAfterCrashWithoutLosingSiblingOrAcknowledgingEarly",
}


def verify_report(report):
    # xUnit escapes theory argument quotes in display names.
    passed = set()
    for case in ET.parse(report).iter("test"):
        name = case.get("name", "").replace(r'\"', '"')
        if case.get("result") != "Pass":
            raise RuntimeError(f"Non-passing browser test: {name}")
        if name.startswith(BROWSER + "."):
            passed.add(name[len(BROWSER) + 1:])
    if missing := REQUIRED - passed:
        raise RuntimeError(f"Missing recovery evidence: {sorted(missing)}")
    for name in sorted(REQUIRED):
        print(f"PASS {name}")


def qualify(work, with_ui=False):
    home = work / "home"
    home.mkdir()
    env = {
        "HOME": str(home), "TMPDIR": str(work), "PATH": os.environ["PATH"],
        "DOTNET_NOLOGO": "1", "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "GIT_TERMINAL_PROMPT": "0",
    }
    if "DOTNET_ROOT" in os.environ:
        env["DOTNET_ROOT"] = os.environ["DOTNET_ROOT"]
    pi = work / "pi"
    pi.mkdir()

    def run(*args, cwd=pi, **kwargs):
        return subprocess.run(args, cwd=cwd, env=env, check=True, **kwargs)

    run("git", "init", "-q")
    run("git", "fetch", "--depth=1", "https://github.com/psmfd/pi.git", PI_COMMIT)
    run("git", "checkout", "--detach", "FETCH_HEAD")
    if run("git", "rev-parse", "HEAD", capture_output=True, text=True).stdout.strip() != PI_COMMIT:
        raise RuntimeError("Unexpected Pi revision")
    receiver = pi / ".psmfd/qualification/managed-history.ts"
    if not receiver.is_file():
        raise FileNotFoundError(receiver)

    run("npm", "ci", "--ignore-scripts", "--no-audit", "--no-fund")
    run("npm", "pack", f"@earendil-works/pi-ai@{MODEL_VERSION}", "--ignore-scripts",
        "--silent", cwd=work)
    archive = work / f"earendil-works-pi-ai-{MODEL_VERSION}.tgz"
    if hashlib.sha256(archive.read_bytes()).hexdigest() != MODEL_SHA256:
        raise RuntimeError("Unexpected Pi model archive digest")
    ai = pi / "packages/ai"
    data = ai / "src/providers/data"
    data.mkdir(parents=True, exist_ok=True)
    run("tar", "-xzf", archive, "-C", data, "--strip-components=4", "package/dist/providers/data")
    run("node", "scripts/check-model-data.ts", cwd=ai)
    for package in "chord tui telemetry codemode mcp ai durable env agent".split():
        run("node_modules/.bin/tsc", "-p", f"packages/{package}/tsconfig.build.json")
    shutil.copytree(data, ai / "dist/providers/data", dirs_exist_ok=True)

    # Keep the checkout's obj files independent of the temporary NuGet cache.
    sidecar = work / "src-sidecar"
    shutil.copytree(ROOT / "src-sidecar", sidecar,
                    ignore=shutil.ignore_patterns("bin", "obj", "TestResults", "build"))
    contracts = Path("packages/agent-runtime/contracts")
    shutil.copytree(ROOT / contracts, work / contracts)
    run("dotnet", "restore", "--locked-mode", "--disable-build-servers", cwd=sidecar)
    run("dotnet", "build", "-c", "Release", "--no-restore", "--disable-build-servers", cwd=sidecar)
    test_home = work / "test-home"
    test_home.mkdir()
    env.update(HOME=str(test_home), FT_TEST_PI_HISTORY_RECEIVER=str(receiver),
               FT_TEST_PI_RPC_RECEIVER=str(receiver))
    if with_ui:
        env["FT_TEST_PANE_TRACE"] = str(work / "pane.json")
    run("dotnet", "src-sidecar/tests/FingerTrap.Sidecar.Tests/bin/Release/net10.0/FingerTrap.Sidecar.Tests.dll",
        "--filter-class", BROWSER, "--fail-skips", "on", "--report-xunit",
        "--report-xunit-filename", "browser.xml", "--results-directory", work, cwd=work)
    verify_report(work / "browser.xml")
    if with_ui:
        title = "renders one recovered Pi turn after interrupted replacements"
        report = work / "ui.json"
        run("node", "node_modules/vitest/vitest.mjs", "run", "test/pane-content.test.ts",
            "-t", title, "--reporter=json", f"--outputFile={report}", cwd=ROOT / "src-ui")
        results = json.loads(report.read_text(encoding="utf-8"))
        passed = [case["title"] for suite in results["testResults"]
                  for case in suite["assertionResults"] if case["status"] == "passed"]
        if passed != [title]:
            raise RuntimeError("Missing recovered pane replay")
        print(f"PASS {title}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--with-ui", action="store_true", help="Replay recovered messages in the UI")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="ft-recovery-") as directory:
        qualify(Path(directory).resolve(), args.with_ui)
