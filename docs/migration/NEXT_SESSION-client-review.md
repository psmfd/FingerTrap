# Resume managed profile qualification

**24 December 2026 · [Current plan for #201](plan-201.html)**

[PR #284](https://github.com/psmfd/FingerTrap/pull/284) merged into dev at 7533921. Both CodeRabbit reviews were addressed. All 24 CI checks passed on b8a17d1. The final notice correction was rate limited for additional bot review. The merged tree matches the tested head and [integrated recovery](https://github.com/psmfd/FingerTrap/actions/runs/51634568787/job/159601958101) passed. [Dev CI](https://github.com/psmfd/FingerTrap/actions/runs/51634568787) passed 15/15.

CF-3aa exercises rpc/abort through the actual sidecar stdio connection with an offline Pi fixture. A second pane remains readable. After shutdown and relaunch the committed pair appears once, the pending journal is unchanged until explicit acknowledgement, and the child registry is empty. Shutdown now waits up to two seconds for confirmed child exits to clear the registry independently of UI delivery. This covers a pending prompt and a graceful host restart. Packaged WebView transport and live provider cancellation remain unverified.

Clean Pi #88 qualification passed 77/77 with zero skips, eight required cases and the UI replay. Five repeated native runs passed. Full sidecar 527 passed, 12 skipped. Blocked UI delivery, PTY smoke, repo checks, Rust fmt and Clippy passed.

Check the draft for `test/201-native-ipc-restart` against dev. Reproduce
with `pnpm --dir src-ui install --frozen-lockfile --ignore-scripts` then
`python3 scripts/ci/qualify_pi_recovery.py --with-ui`. Confirm the named
NativeIpc test and replay before review. Keep #282 Windows follow-up,
managed activation and production pins unchanged. Next test the packaged
shell and WebView offline with isolated synthetic data.

## Historical review readback

# Next session — Pi upgrade and SDK evaluation

The [active tracker and first execution plan](STATUS.md#pi-upgrade-and-sdk-evaluation-tracker--2026-11-18)
supersede the resume action in the historical review readback below.

```text
Fetch origin and read CONTRIBUTING.md, docs/migration/STATUS.md,
docs/migration/issue-ledger.md and the latest WORK_LOG entry.
Resume from the active Pi upgrade and SDK evaluation tracker in STATUS.

The maintainer agreed to keep executable/RPC for the Pi upgrade and evaluate
the SDK against the same qualified fork revision once profile isolation is ready.
The first execution plan was approved. The read-only fork delta is complete
and recommends a scoped v1.5.2 port for qualification, with v1.3.0 as fallback.
Verified #225 passes CF1-01 through CF1-03. CF1-04 passed on #230 candidate
14445949024. The maintainer merged #230 as 34a755a with the same reviewed tree.
Integrated CI is 14/14 and CodeQL passed. Packaging and the four macOS CI
jobs passed on local Tart runners. Verified integrated artifact 14456220605
and production Pi v0.85.1-psmfd.1 passed CF1-05 real Pi PTY and CF1-06 native
Pi RPC in separate Tart guests. CF1-06 used a guest loopback model and proved
stream, abort/recovery, confirmation and session resume. All owned guests
and runners were removed. Worksheet evidence is six PASS and six BLOCKED.
Next: scope CF1-07 supported provider login and its guest network and
credential-entry path.

Keep the baseline at v0.85.1-psmfd.1. #219 remains deferred until baseline
acceptance and a separate reviewed comparison plan. Preserve all release,
backend and activation gates. Both bounded live validations already passed
with cleanup. Preserve private evidence and unrelated files and never reuse
cleaned pointers. Keep the handoff separate from test/client-normal-quit.
```
