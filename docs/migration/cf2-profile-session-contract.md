# CF-2a · Profile and session compatibility review

**Proposal for [#201](https://github.com/psmfd/FingerTrap/issues/201) under
[#216](https://github.com/psmfd/FingerTrap/issues/216).** Start with read-only
session discovery in two profiles. A test can prove which sessions each
profile sees before any managed process is allowed to start.

## Released baseline

[FingerTrap v0.6.1](https://github.com/psmfd/FingerTrap/releases/tag/v0.6.1)
is source commit `a47bf990228b446c5b2f8ef9d035874375dab4fa`. It shares tree
`54f35c37173607c20e303d2f8e51f6f63dab2b2a` with dev `806555f`.
Keep executable Pi `v0.85.1-psmfd.1` at fork revision
`e7d09c9dc5fca409f46a5476669e3c0404054d69`. The [qualification harness](../../scripts/qualify-client-baseline.py)
pins the Apple Silicon archive and executable digests. The npm development
dependency alone cannot identify the fork. SDK runtime and dependency closure
remain unselected.

| Released behavior | Compatibility requirement |
| --- | --- |
| [Program.cs](../../src-sidecar/src/FingerTrap.Sidecar/Program.cs) constructs one default SessionStore and WorktreeReconciler. Their default roots use the operator home. | Keep both defaults for user-managed callers. Managed consumers must require the selected profile's SessionsDir and WorktreeManifestsDir. Never change process-wide HOME. |
| [RpcSurface.cs](../../src-sidecar/src/FingerTrap.Sidecar/Ipc/RpcSurface.cs) exposes zero-argument sessions/list and worktrees/list. [api.ts](../../src-ui/src/api.ts) uses sessionPath for PTY and RPC resume. | Preserve these methods and their missing-cwd behavior. Keep the managed path separate and update both languages together when extending IPC. |
| [PiLaunchContextResolver](../../src-sidecar/src/FingerTrap.Sidecar/Runtime/PiLaunchContextResolver.cs) accepts no production managed selection and rejects managed session paths. | Keep both refusals until trusted selection and containment tests pass. Never forward a WebView-supplied managed path. |
| [Profile v1](../../packages/agent-runtime/contracts/runtime-profile.v1.cases.json) has 25 shared cases. [S1](profile-foundation.md) defines a pure layout. | Reuse profile v1 and the [S3](s3-launch-foundation.md) verified artifact and replacement environment. Path projection alone cannot establish filesystem containment. |

## Proposed contract for review

The shell keeps the credential boundary. The UI requests an operation and
displays sanitized results. The sidecar binds each pane to a trusted profile
and a verified runtime for its lifetime. It owns launch, path checks, terminal
and RPC routing, child cancellation and disposal. A future JavaScript worker
gets only one session, selected resources and narrow operations. It cannot
select host paths, import the parent environment or invoke arbitrary host RPC.

- **Persistent identity.** Scope a session to profile ID, runtime ID and a
  sidecar-issued opaque session reference. Rebuild references on fresh listing
  after restart. Resolve a reference only against that profile's verified
  listing. Recheck ownership, containment, file identity, expected session
  header and cwd at use. Reject ambiguous, stale, linked or replaced entries.
  Parent references and worktree records must stay inside the same scope.
- **Live identity.** Give each launch a new generation. Capture it in the
  sidecar's routing table. Never deliver a delayed event to a replacement
  process, even if the pane ID and persisted session are unchanged.
- **Command/event v1.** Proposed internal adapter envelope fields are
  `version`, `generation`, `requestId`, `kind` and a kind-specific `payload`.
  A start binds a verified session. Prompt, steer, follow-up, abort and close
  target the bound generation. Replies correlate by request ID. Stream events
  carry a per-generation sequence and the originating request ID. Emit exactly
  one terminal success, failure or cancellation per accepted request, including
  on child exit. Reject duplicate IDs, unknown versions and unsupported kinds
  before dispatch. On overflow, stop the affected stream and report failure.
  This is separate from the existing Pi wire protocol and adds no public IPC.
- **State and credentials.** Select the exact executable, manifest, tools,
  cwd and replacement environment once. Narrow these for descendants. Keep
  meters, temporary files and identity overrides under the selected profile.
  Key identity overrides by canonical repository and require explicit import.
  Use credential references only. Reject unavailable providers before launch.
  Never include secrets in session projections or diagnostics.

## First proof and exit criteria

1. **CF-2b, shared fixtures.** Use two synthetic profiles A and B with equal
   session IDs, distinct markers and a third marker in a fake operator home.
   List concurrently and after recreating both contexts. Expect one local
   marker per profile and zero ambient reads. Keep a user-managed control
   that can see the operator fixture. Include corrupt metadata and an absent
   profile root. Neither may cause fallback.
2. **CF-3, sidecar integration.** Start with a failing test for cross-profile
   browse and resume. Exercise duplicate IDs, traversal, links and file swaps
   between list and resume. Verify rejection before spawning. Test both PTY
   and RPC paths and worktree ownership. Keep project trust and missing-cwd
   behavior explicit.
3. **CF-3/4/7, full proof.** Run two profiles, meters and child processes
   concurrently. Abort or crash one child, restart, relist and resume both
   histories. Require no credential crossover, duplicate extension loading or
   writes outside approved state and workspace roots. Include read-only
   checks of operator Pi state, global package locations and shell startup files.

The [shared cases](../../packages/agent-runtime/contracts/session-isolation.v1.cases.json)
exercise real profile parsing against a synthetic directory map. Reads mean
attempted directory lookups. Restart means reconstructing the profile contexts
over the same map. This does not prove actual filesystem or process isolation.
The pinned CLI's [pre-trust migrations](s3-launch-foundation.md) and the
managed resolver's resume refusal remain blockers for live managed resume.
Keep [ADR-0034](../../adrs/0034-own-agent-runtime-and-retire-pi-config.md) gates intact.

## CF-3a read-only discovery

The host constructs one internal [ProfileDiscovery](../../src-sidecar/src/FingerTrap.Sidecar/Sessions/ProfileDiscovery.cs)
per pane with a validated profile and absolute workspace. It reuses the
session and manifest parsers on bounded snapshots. It has no IPC entry
point. Existing operator defaults remain separate. Invalid numeric schema
versions now skip a corrupt record in both modes.

- Session ownership requires a matching raw workspace and a unique ID
  in that listing. A missing workspace still yields a missing-cwd row.
  Only exact, listed, non-self parent paths survive. No parent is opened.
- Manifest ownership requires an exact repository match and the supported
  `.worktrees/<sessionId>` layout. Return metadata only. Git locks, WIP
  refs and PIDs have no reliable profile identity, so no Git or liveness
  probe runs. Profile-qualified worktree names remain S5-C work.
- Missing storage fails without creating it. Links, duplicate ownership
  and excess input fail the listing. Initial internal budgets are 200
  entries per directory, 200 session files, 8 MiB per session, 64 KiB per
  manifest and 64 MiB per scan. Revisit budgets before UI integration.
  No results are cached between calls.
- Path checks assume a trusted application root and a stable host-owned
  directory tree. Check components before and after opening, and check the
  link count on the opened file. These checks do not provide atomic
  containment against an adversary concurrently replacing directories.
  Session paths and manifest values remain internal, untrusted metadata.
  Never use them as launch authority or forward them directly to the UI.

Before enabling resume, bind opaque references to the selected profile,
runtime and file identity, revalidate at use, and independently qualify
the managed startup policy. No managed launch is enabled by this slice.

## CF-3b managed listing references

A host-supplied [browser](../../src-sidecar/src/FingerTrap.Sidecar/Sessions/ManagedSessionBrowser.cs)
owns one immutable profile, runtime and workspace through its discovery
context. Only tests currently inject one. The zero-argument sessions/list
response replaces file and parent paths with opaque sessionRef and
parentSessionRef values. Opening a new listing invalidates prior references,
including when the refresh fails. Restart requires a fresh listing.
The browser omits repository-wide orphan data. Production managed settings
no longer get operator browser stores when a host selection is unavailable.

Both pty/spawn and rpc/spawn reject an unknown reference or a reference
combined with a path. A recognized reference triggers a fresh bounded scan
and requires the same workspace, session header ID, file identity and byte
digest. Even an append requires refresh. Filesystem errors return a generic
message. Neither the reference nor the validated file is sent to Pi.

The UI threads managed rows by reference and disables both actions.
User-managed callers retain sessionPath and their missing-cwd behavior.
Before enabling either managed action, qualify the exact runtime against
the startup policy and provide a handoff that preserves file identity
through use. The current checks cannot prevent changes after validation.
A real managed history resume has not been demonstrated.

## CF-3c profile storage

The shared layout fixture now covers settings, shared extension state,
meter logs and repository identity storage in addition to sessions,
worktree manifests, caches and temporary files. The [runtime package](../../packages/agent-runtime/README.md)
documents explicit meter bindings, limits and identity preview. Source
imports remain inactive. The two existing meter entry points, token log parser and incremental
usage aggregation changed in the imported inventory.

Managed worktree discovery requires an exact workspace match and a path
under `.worktrees/ft-<profile length>-<profile>-<session>`. The length
distinguishes hyphenated profile/session pairs. The manifest stays under
the selected profile. Exact bare legacy paths are ignored without touching the old files.
Copied sibling records, unsafe paths and duplicate qualified IDs fail closed. The legacy reconciler is unchanged. Discovery is read-only.
Creation, recovery and reaping remain separate operations requiring proof
of host and process ownership.

Identity preview implements the opt-in design from
[pi-gh-identity-guard #10](https://github.com/psmfd/pi-gh-identity-guard/issues/10).
The only supported legacy inputs are explicitly selected, untracked
`.gh-expected-identity` and `.pi/expected-identity` files. A trusted host
supplies the repository root and confirms index status twice. Tests use
synthetic logins and a simulated index. The production host must verify
index status and present the selected profile, source and candidates to
the user before confirmation. No automatic migration or credential lookup.

## CF-3d child meter handoff

The [child snapshot](../../packages/agent-runtime/runtime/child-meters.ts)
transfers the effective token switch, policy and cache label for one root
session. The host must select the profile, runtime and session independently
and use a fresh, private channel per launch. Paths and credentials stay out
of the snapshot. The receiver rejects a different scope before registration.

The [process tests](../../packages/agent-runtime/runtime/test/child-meters.test.ts)
launch Node fixtures concurrently with the same root session ID and different
profiles. A misrouted child fails before writing while its sibling records
a turn. Fresh processes then append under the selected profiles. These tests
use synthetic events and controlled module imports. Next qualify resource
selection and duplicate discovery under the verified launch contract.
Production subagent dispatch, cancellation, crash recovery and live resume
still require separate proof. The identity host must also keep the index
stable throughout each preview and confirmation, including publication.

## CF-3e managed resource selection

[RuntimeArtifact](../../src-sidecar/src/FingerTrap.Sidecar/Runtime/RuntimeArtifact.cs)
requires single-link regular files throughout the managed artifact inventory.
Verify the link count and hash through the same open handle. A distributor
must materialize private files, including dependencies, instead of hard-linking
them from a package cache. The executable cannot double as an extension.

[Managed launch tests](../../src-sidecar/tests/FingerTrap.Sidecar.Tests/ManagedLaunchTests.cs)
check the PTY and RPC argument lists against an ordered descriptor with a
same-named project extension. Automatic extension discovery is disabled and
each selected path occurs once. Duplicate selection fails before dispatch.
Separate copies of equivalent code are still separate files. Proving that
the selected runtime suppresses global, package and project discovery during
startup and reload requires runtime qualification. Keep activation gated.

## CF-3g RPC child recovery

[Pi #84](https://github.com/psmfd/pi/pull/84) merged with the
[qualified tree](evidence/cf3f-pi84/README.md). The updated sidecar also
passed the [same-profile restart check](evidence/cf3g-recovery.json)
using that candidate on Apple Silicon. Run the [host qualifier](../../scripts/qualify-managed-sidecar.py)
with the existing test host build procedure, a fresh host digest and
`--shared-registry`. The report here omits the unchanged runtime inventory
and refers to the [original inventory](evidence/cf3f-pi84/host.json).

The supervisor owns `rpc-children_<profile>_<runtime>.json` under the
application root. Both IDs are validated and cannot contain underscores.
Entries carry both IDs. A copied foreign registry is rejected before PID
inspection. Managed settings without a matching host selection cannot
reap from the operator registry. User-managed sessions retain the original
path and JSON fields. All cooperating sidecars lock a stable sibling
`.lock` file during updates. Keep it in place when cleaning stale data.

Recovery remains best effort. After one second of lock contention or on
unreadable data a sidecar can skip an update. It preserves an entry if
it cannot establish that the owner is gone. Orphan cleanup requires an
exact child start time and checks again before terminating the process
tree. Old sidecars do not participate in this lock. This assumes private
stable host storage and cannot make OS PID checks and termination atomic.
The live test covers clean exit and restart while another sidecar is
active. Dead owners, inaccessible processes and PID reuse use injected
probes. A forced crash during a billed operation has not been exercised.

## CF-3h controlled Pi meter qualification

The [qualifier](../../scripts/qualify-pi-meters.py) stages the migrated
TypeScript modules and tier map beside a single explicitly selected
[fixture extension](../../scripts/fixtures/pi-meters.ts). It uses the
[Pi #84 Apple Silicon candidate](evidence/cf3f-pi84/README.md#reproduction)
with managed-v1, an isolated environment and an in-process synthetic
provider. No package install or provider credentials are needed.

Three Pi processes share a project. All three must report RPC readiness
before model selection and a synthetic prompt. Alpha and beta use the same
meter session key with different models, usage and cache tags. The third
profile disables both meters. The qualifier repeats the launches on the
same storage, checks the first rows remain byte-for-byte intact, and
requires successful assistant responses even when recording is disabled.
It compares the project, staged sources and synthetic operator .pi trees
after each round.

[Recorded evidence](evidence/cf3h-meters.json) shows six assistant turns,
two rows per enabled log and no disabled log. Reproduce from the repository
root with RUNTIME pointing to the verified candidate directory.

```sh
python3 -B scripts/qualify-pi-meters.py --binary "$RUNTIME/pi" \
  --sha256 5c1390da04472de693b8291c6c7569d64dc429d671f2b8c123017bc414139171
python3 -B -m unittest discover -s scripts/tests -p 'test_pi_meters.py'
```

This proves direct RPC recording across fresh Pi processes. The fixture
supplies a fixed meter key. It does not resume Pi history. CF-3i extends coverage to the qualification sidecar.
Production loading, credential access and subagent dispatch remain gated.

## CF-3i hosted meter sessions

Pi writes files directly in the explicit `--session-dir`. The managed
browser now reads that layout and the existing per-workspace directories
with one shared session cap. Both paths use the same single-link checks,
workspace filter, duplicate-ID rejection and bounded snapshot reader.

The qualification executable accepts an optional eighth argument for a
host-selected workspace. Only this test build connects the managed browser
to the existing sessions/list method. The production host remains unchanged.

The [hosted check](../../scripts/qualify-managed-sidecar.py) launches
alpha and beta against the same project with the same pane ID. The
selected fixture uses each profile's Pi session_start ID as the meter key.
It enables synthetic recording in memory because the host still rejects
startup settings. Each profile completes a turn, stops, restarts and
creates a second session. The test compares IDs from rpc/getState with
the token filenames and browser listing, checks cache attribution and
verifies that earlier meter records survive. A temporary fixture substituting
the pane ID for the session ID failed the log check.

The [hosted report](evidence/cf3i-hosted-meters.json) references the
unchanged Pi #84 files and the [direct fixture inventory](evidence/cf3h-meters.json).
The two runs matched on Apple Silicon. To repeat with .NET 10 and the
[verified candidate](evidence/cf3f-pi84/README.md#reproduction) in RUNTIME,
publish in a scratch tree to keep RID-specific restores out of tracked locks.

```sh
work=$(mktemp -d)
git archive HEAD src-sidecar | tar -x -C "$work"
dotnet publish "$work/src-sidecar/tests/FingerTrap.Sidecar.Qualification" \
  -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -o "$work/host"
host="$work/host/FingerTrap.Sidecar.Qualification"
python3 -B scripts/qualify-managed-sidecar.py --meters --host "$host" \
  --host-sha256 "$(shasum -a 256 "$host" | awk '{print $1}')" --runtime "$RUNTIME" \
  --binary-sha256 5c1390da04472de693b8291c6c7569d64dc429d671f2b8c123017bc414139171 \
  --source-revision e1ce502930a5f59c7a4a60d19b27076da5a290ae --report "$work/meters.json"
```

**Resume remains blocked.** Both PTY and RPC reject the prior host's
reference. A fresh reference passes validation and reaches the explicit
resume refusal. The current managed-v1 policy has no history handoff.
Before enabling resume, define and test how the selected runtime consumes
the verified session without reopening an untrusted path. Include a swap
between validation and use, an interrupted launch and cross-profile refusal.

## CF-3j verified history snapshot

The [managed browser](../../src-sidecar/src/FingerTrap.Sidecar/Sessions/ManagedSessionBrowser.cs)
can now claim a listed session for an internal transfer. A fresh bounded
scan captures the selected file's bytes from the same read used to check
the session header, workspace, file identity and digest. A listing refresh
during that scan invalidates the claim. Only one claimant can consume the
reference. Ordinary listing and validation do not retain history or consume
references.

The [snapshot](../../src-sidecar/src/FingerTrap.Sidecar/Sessions/ManagedSessionHistory.cs)
carries the profile, runtime, workspace, session ID, byte count and SHA-256.
It never reopens a file. The transfer requires UTF-8 JSONL objects with
unique properties, a single leading v3 session header and a nonblank type
on every record. These are framing checks. They do not validate the complete
Pi entry graph or authorize following paths embedded in history.

A cancelled scan leaves the reference available. After a claim, any write
attempt consumes the snapshot, even if it fails after one byte. Discard
partial output and relist before retrying. Snapshot identity applies at
claim time. The snapshot supplies no authority to append to the original
file after it changes.

The [tests](../../src-sidecar/tests/FingerTrap.Sidecar.Tests/ManagedSessionBrowserTests.cs)
replace a source after claiming it and compare a FakePi child's digest of
stdin against the original bytes. The child receives no source filename.
Additional controls cover malformed input, replay, cancellation, partial
writes and claims from another profile. Removing reference consumption
made the competing-claim test fail.

Repeat with .NET 10 from the repository root.

```sh
dotnet test src-sidecar -c Release -- --filter-class '*ManagedSessionBrowserTests'
```

**Remaining gate.** No IPC operation exposes the snapshot. The CF-3i
hosted check still expects PTY and RPC resume to fail. Before enabling
resume, a trusted Pi receiver must verify the selected scope, complete
length and digest before parsing, reject invalid history and acknowledge
the expected session before prompts are admitted. A separate write policy
must prevent lost updates when the original file has changed. The test
child proves byte delivery only.

### CF-3k and CF-3l verified history handoff

[Pi #85](https://github.com/psmfd/pi/pull/85) supplies an in-memory
receiver for a subset of v3 text histories. FingerTrap supplies a private
request pipe and a dedicated reply pipe for qualification. The trusted
launcher chooses the profile, runtime, workspace and session independently.
The workspace string must match exactly, including filesystem aliases.
No session filename, credential or history is passed on the command line.

1. Consume a claim once, even on cancellation or a partial write. Send a
   UTF-8 JSON line containing a random nonce and the expected receipt
   (profileId, runtimeId, workspace, sessionId, length and digest), followed
   by the exact captured bytes. The request does not require EOF.
2. Pi verifies the selection and bytes, restores context and returns its
   receipt with the nonce. The test adapter closes the reply pipe. The
   caller supplies cancellation, a deadline and process cleanup. Reject
   replies over 64 KiB, duplicate keys, trailing data or any mismatch.
   The nonce prevents reuse of an old reply. A trusted child and private
   pipes are essential since a child could simply echo the header.
3. Rescan the same managed scope after acknowledgement and once more
   when checking a proposal. Reject a refreshed listing, changed file
   identity, changed digest or missing session. A failed check consumes
   the preflight. Pending entries stay in memory.

**CF-3l write policy.** No write is authorized by preflight. Even a successful rescan can race
another writer. Before accepting durable changes, bind the proposed entries
to the receipt and enforce an atomic comparison and commit across all
writers, or preserve a separate continuation without replacing the base.
Pane resume, provider dispatch and the production runtime pin stay unchanged.

Run the optional two-profile pipe test with .NET 10 and Node 24 on PATH.
Use a trusted Pi checkout at 3bb058d2aab16957839b947873d6ff521e48e87c
with its locked dependencies and compiled workspace packages available.
The fixture imports the receiver directly. Without this variable the two
external inspection cases skip. CF-3s has its own opt-in below.

```sh
FT_TEST_PI_HISTORY_RECEIVER="$PI_ROOT/.psmfd/qualification/managed-history.ts" \
  dotnet test src-sidecar -c Release -- --filter-class '*ManagedSessionBrowserTests'
```

### CF-3m isolated session continuations

The qualification host can save **a new session** after Pi restores the
base. Pi writes directly to its own session file. A sidecar lock cannot
serialize those writes, so the host never replaces or appends to that file.
The original and continuation have independent IDs and each counts toward
discovery limits. A continuation contains the captured history plus one
new user message. It has no source path or parent-session pointer.

The trusted host supplies a continuation intent with the expected user
text and a fresh session UUID. It must retain the UUID before attempting
the save and reuse it across retries. Only then may the adapter include
one `proposal` alongside the nonce and receipt. The host checks the role,
exact text, entry ID, parent at the captured leaf, timestamps and absence
of additional fields. A read-only handoff rejects a proposal. Checking or
saving consumes the capability even on failure.

Pi writes `.jsonl` sessions. Host-only continuations use the same v3
format in `<uuid>.ft-continuation` at the root of the sessions directory.
The managed browser lists both together. Both share the 200-session and
200-entry directory caps. The CF-3a 64 MiB budget for Pi files stays
intact. All host continuations together have a separate 8 MiB budget,
so the combined scan reads at most 72 MiB. An append within Pi's budget
cannot consume a continuation reservation. The host serializes its own
writes. As in CF-3a, the directory tree must be stable and the host must
be the only writer of continuation files. New files or over-limit writes
by other processes can still exhaust discovery limits.

The host checks for a free root slot before staging. It flushes the staged
file, reserves the continuation bytes and a session slot during the rescan,
then verifies staged content, listing generation and base version. The
same-directory move without overwrite commits the save. Before the move,
an interruption leaves at most a staging file. After the move, recovery
can locate the committed session by the retained UUID even if the caller
never received the acknowledgement. A repeated publication with that UUID
fails closed. Reconcile the existing session instead of allocating a new
ID. The fixture simulates a lost acknowledgement using a retained ID.
CF-3n adds internal restart recovery. Production handling remains gated.

Repeat the two-profile test above to save, relist with a new browser and
reopen each continuation in a fresh Pi receiver. The fixture uses synthetic
messages and no provider. A failed save attempts to remove its staging file.
A process crash can leave a private temporary file that discovery ignores
as history but counts toward the directory limit. Recovery, power-loss
durability, user-visible branch selection and live PTY/RPC integration
remain open. No public operation enables these saves.

### CF-3n continuation recovery

Before moving a staged history into place, the sidecar flushes and publishes
`.pending-continuation.json` under the profile root. The record contains a
format version, attempt UUID, session UUID, a digest of the profile root,
profile ID, runtime ID and workspace together, and a digest of the expected
continuation. It contains no prompt, transcript, credentials or raw paths.
The sidecar serializes saves and recovery with a persistent lock file.
Only one save can await acknowledgement per profile across all workspaces.
The host must still own the directory tree. The digests check consistency
and cannot authenticate a party that can replace both files.

On restart use the same profile, runtime, application root and original
workspace path. The directory itself may have been removed.
Call the internal `RecoverAsync` before attempting another save.

| Observation | Action |
| --- | --- |
| No record | There is no pending acknowledgement. An interrupted staging attempt may have left temporary files. |
| Published | Match the ID to a unique listed continuation at the expected path and verify its full digest. A retired workspace can acknowledge this result to release the profile for other saves. Validation and history claims still require the workspace directory to exist. |
| Unconfirmed | The expected file is absent. A stop before publication and a later deletion look alike. Reconcile with the operator before dismissing the attempt. Never replay a prompt automatically. |
| Error | Preserve the root. Check for a competing host, wrong selection, damaged marker, changed continuation or invalid listing before retrying recovery. |

Only after recording the result should the host pass the observed receipt
to `AcknowledgeAsync`. This repeats discovery and compares the attempt and
publication state before deleting just the marker. It never deletes a session.
A missing or stale receipt cannot clear a newer attempt.

Repeat the CF-3l test command to run the browser suite. A new .NET test
process receives the synthetic root alone and verifies the session digest.
The two optional Pi probes reopen the saved messages before acknowledgement.
This covers process restarts and lost replies. It does not demonstrate
power-loss durability, automatic orphan cleanup or live pane recovery.

### CF-3o hosted continuation recovery

Use synthetic fixtures only. Run the qualification host with absolute paths
and the original workspace path, even if that workspace no longer exists.

```text
--continuation-recovery <app-root> <settings-fixture> <original-workspace>
```

1. Inspect the result. For `none`, stop. On error, preserve the profile
   and investigate using the [recovery table](#cf-3n-continuation-recovery).
2. For `unconfirmed`, leave the marker in place and reconcile the attempt
   with the operator. A missing file can mean publication never finished
   or someone removed the file later. Never replay the prompt automatically.
   If the outcome remains unresolved, stop without acknowledging.
3. For a verified `published` result or an `unconfirmed` attempt the operator
   has agreed to dismiss, record the session ID, observed state and decision
   in the qualification log before acknowledging.
4. Only then repeat the command with `--ack <receipt>` using the receipt
   from that inspection. A matching receipt verifies the observed state.
   The caller is responsible for reconciliation and recording the outcome.
   Success removes the pending marker and leaves session history intact.
   If the receipt is rejected, inspect again before making a new decision.

### CF-3p forced process termination

Run the browser suite from CF-3l or filter to
`Continuation_ProcessDeathReleasesLeaseAndPreservesCommittedHistory`.
The parent stops a test process at two file reads under the journal lock.
At each pause, the parent checks that recovery in the same profile fails
while a second profile can save and acknowledge a continuation.

- During staging, termination leaves a private temporary file. The browser
  lists only the original session and finds no pending acknowledgement.
- During recovery after publication, termination leaves a pending marker.
  The parent recovers the saved ID and verifies the history digest before
  acknowledgement. With `FT_TEST_PI_HISTORY_RECEIVER` configured, the
  offline Pi receiver also verifies both messages in the recovered branch.

The test uses synthetic text and stops a sidecar test process. It does
not cover power loss, termination during the final rename, or resuming
a live provider session.

### CF-3q and CF-3r offline managed session inspection

The [Pi #86 receiver](https://github.com/psmfd/pi/pull/86) adds
`inspectSession(applicationRoot)`. Run the CF-3l command above with
`PI_ROOT` set to the verified checkout. The fixture loads code from that
checkout directly. Use only trusted sources and synthetic histories.

The test host clears the child environment, supplies an isolated home and
passes the application root independently of the history frame. For both
the original and recovered branch, the receiver opens a private in-memory
copy in a managed Pi session with no tools or extensions. Before returning
a receipt, the adapter compares the restored messages with the full verified
context and expected fixture text, and checks for unexpected pending entries.
Startup metadata stays on the private copy. No provider prompt is sent.

Both profile cases deliberately supply a relative application root during
recovery. Inspection must fail without a receipt. The claim is spent and
the journal remains pending. A fresh browser recovers the same attempt,
relists, claims and inspects the branch before acknowledgement. The test
checks that both histories are byte-for-byte unchanged and the isolated
home is empty. The forced termination case also inspects the recovered
branch when the receiver is configured. Without it, that case still tests
local crash recovery. This fixture does not enable live pane resume.

### CF-3s persistent read-only RPC recovery

The [Pi #87 qualification receiver](https://github.com/psmfd/pi/pull/87)
keeps one in-memory AgentSession open for repeated `get_messages` reads.
Use a trusted checkout at `abdada57110a889da744dcf28bd0ed2c8e979328` with
the CF-3l prerequisites. The following command runs the previous inspection
cases and the persistent process test. Both variables select executable
test code. Use synthetic histories only.

```sh
receiver="$PI_ROOT/.psmfd/qualification/managed-history.ts"
FT_TEST_PI_HISTORY_RECEIVER="$receiver" FT_TEST_PI_RPC_RECEIVER="$receiver" \
  dotnet test src-sidecar -c Release -- --filter-class '*ManagedSessionBrowserTests'
```

1. Launch one Node test child per profile with an empty environment except
   for its isolated home and host-selected roots. Send the CF-3k header
   and exact snapshot. A different profile fails before a receipt is sent.
2. In this private fixture the first response line frames the complete
   receipt. Pass only that line to the existing verifier. Bind the
   preflight once for reads, consuming the option to save a proposal.
3. Recheck the listing generation, file identity and digest before dispatch
   and before accepting a reply. Each pipe carries one outstanding request
   with a fresh ID. The child allows only correlated `get_messages` reads.
   A stale selection requires a new claim. Close stdin for orderly exit.
4. Kill one child while its sibling stays available. Confirm the pending
   attempt survives. Restart from a fresh claim, read both messages twice
   and close the child before acknowledging. Refresh the sibling listing
   during a read and verify its response is rejected and its marker retained.

This tests a read-only subset of Pi RPC with a bounded test transport.
The standard CLI and pane launch paths remain gated. Prompt handling,
provider recovery and automatic replay are outside this qualification.

## Issue 201 acceptance checkpoint

| Requirement | Evidence and remaining work |
| --- | --- |
| Common profile | Profile v1 and its shared C# and TypeScript fixtures cover storage and references. Credential resolution belongs to CF-4. |
| Consumer migration | Session listing, worktree discovery, meters and RPC child ownership have scoped contracts. Worktree execution and subagent dispatch remain gated. |
| Explicit launch | The candidate passed PTY and RPC checks. Managed history resume still requires a verified handoff, and real auxiliary children need qualification. |
| Concurrent and failed sessions | CF-3p covers interrupted saves. CF-3s adds read-only RPC crash recovery and sibling survival. Live pane crash and resume proof remains open. |
| Extension discovery | The corrected candidate passed all 18 direct cases and both hosted profiles. The production pin is unchanged. Both migrated meters passed direct Pi RPC qualification. CF-3i also covers hosted RPC recording and relisting. |
| Repository identity | Opt-in import and profile storage are covered. The trusted host must maintain Git index stability and provide confirmation UI before enabling import. |

Keep [#201](https://github.com/psmfd/FingerTrap/issues/201) open through the
remaining integration work. No production selection or SDK adoption follows
from this checkpoint.

### Recovery before replacing a managed host

**Check storage compatibility before rollback.** After draining the host,
reconcile any pending marker with a CF-3n-aware host before switching
versions. Preserve the complete original root if reconciliation fails.
Inspect each profile's `agent/sessions` directory for `.ft-continuation`
files. Sidecars predating CF-3m list only `.jsonl` histories. A successful
drain does not make the newer files visible in an older browser.

If any continuation exists and the replacement lacks support or its
compatibility is unknown, preserve the entire original application root,
the retained save IDs and the matching continuation-aware host and runtime.
Use fresh storage for the older host. To recover a saved continuation,
return to the preserved root with the compatible host and original profile
and workspace, relist, and verify the session against its retained ID.
Never rename continuations to `.jsonl` or retry with a new ID just because
the older browser cannot display them.

Qualification uses fresh storage. Before reusing an application root across
a runtime change, upgrade or rollback, stop new launches and drain every
pane under the original host. Verify the original registry is empty and no
child or descendant remains. After an interruption, retain the original
host and profile/runtime selection for recovery. If cleanup cannot be
verified, require operator reconciliation before reuse. A replacement
cannot recover records from another scope or an older registry layout.
Never copy or retag records to authorize termination. Persistent managed
activation requires a tested drain or handoff across these transitions.

### CF-3t automated recovery qualification (#280)

From the repository root on Linux or macOS with Git, tar, Python 3.10+,
.NET 10 and Node 24 with npm on PATH, run
`python3 scripts/ci/qualify_pi_recovery.py`. The managed-pi-recovery job
runs this command on Ubuntu. Setup needs public GitHub, npm and NuGet
access. No provider account or local Pi installation is needed.

The [runner](../../scripts/ci/qualify_pi_recovery.py) fetches the exact
public Pi commit, installs locked dependencies without lifecycle scripts,
checks the model archive digest and manifest, and compiles the receiver's
workspace dependencies. It restores the sidecar in locked mode. A separate
test home and an allowlisted environment keep operator settings and tokens
out of the synthetic tests. Both FT_TEST_PI_HISTORY_RECEIVER and
FT_TEST_PI_RPC_RECEIVER select the same source file. Temporary files are
removed on exit.

Expect two profile inspections, process death and persistent RPC restart
in the PASS lines. Missing files, skips, absent cases and failed tests
fail the job. For a negative control, point both receiver variables at a
nonexistent file when running the CF-3s suite directly. When renaming a
test, review the expected names against its actual xUnit output.

To update the test input, review a merged psmfd/pi commit including its
lockfile and qualification workflow. Change PI_COMMIT in the runner,
reconcile package order and verify any new model version and SHA-256
against the reviewed Pi workflow. Repeat the run from a clean checkout.
Keep runtime manifests and installation defaults unchanged. This check
covers read-only recovery and cannot authorize live resume or a release.

### CF-3u crash before publication (#201)

The runner requires a fifth named result. Two real Pi receiver processes
restore separate synthetic histories. The test child stages an additional
user message with Pi's in-memory append API and reports a correlated
checkpoint only after checking the pending entry. No proposal or durable
acknowledgement is returned. The host checks the outstanding recovery
record, verifies the sibling, kills the first child and waits for exit.
Reopening from the original digest must return exactly the two committed
messages, with the sibling still usable.

The append API disposes the read-only session. This covers a pending entry
in a live child, leaving a writable AgentSession turn, post-commit retry
and real pane rebinding for separate qualification. No production command
or provider is involved.

### CF-3w post-commit recovery and RPC pane rebinding (#201)

[Pi #88](https://github.com/psmfd/pi/pull/88) added a single-use in-memory
turn with a fixed faux response. The test-only revision in
`scripts/ci/qualify_pi_recovery.py` selects its merge commit. Reproduce on
Linux or macOS using the CF-3t command. The sixth required result is
`OfflinePane_RebindsAfterCommitWithoutReplayOrEarlyAcknowledgement`.

The [test](../../src-sidecar/tests/FingerTrap.Sidecar.Tests/ManagedSessionBrowserTests.Rebind.cs)
runs two real RpcPaneService instances with separate managed profiles,
the same pane ID, workspace and initial session ID. The test launcher uses
the managed replacement environment. Its Node interpreter and Pi checkout
are external test inputs. The [adapter](../../src-sidecar/tests/FingerTrap.Sidecar.Tests/pane.mjs)
carries small synthetic frames over the private test RPC connection.

1. Run the Pi turn against verified history. Validate completion and
   propose only the authorized user text. The synthetic assistant reply
   stays in memory. The existing sidecar validates and publishes the
   continuation under its own ID.
2. Kill the writer before journal acknowledgement. Wait for the exit pump.
   Rebuild from the pending journal and a fresh listing, checking the
   persisted digest. Invalidate the first replacement's listing and
   verify the pending record survives its shutdown.
3. Reuse the pane ID with a fresh generation. Reject both prior generation
   IDs and a repeated turn. Confirm exactly one committed user message in
   addition to the seed before acknowledging. Reject a second acknowledgement.
4. Confirm the sibling still responds, only one continuation exists and
   both registries are empty after the exit notifications.

Generation checks here belong to the qualification adapter. Production
IPC, the WebView, PTY resume and the runtime pin remain unchanged. Further
work must cover delayed UI events during replacement, assistant persistence
and cancellation in the assembled client. This test grants no production
launch or replay authority.

## CF-3x through CF-3z · Complete offline turns and replacement events

The trusted host opts into a pair with an expected provider and model.
It verifies a user entry for the authorized prompt and a completed assistant
entry linked to that user. Only plain-text blocks with thinking off and a
normal stop are qualified. The user-only contract still accepts one entry.
The existing size limit, digest, staging file, journal and atomic move cover
the whole branch. A journal acknowledgement never resubmits the prompt.

The UI keeps the layout slot but allocates a fresh RPC session ID per launch.
Only a current exited RPC pane can be replaced. Exit suppresses duplicate
notices and control actions. Queued transcript events can still reach the
original pane until close or replacement removes its route. Replacing only
the affected DOM node keeps the sibling composer focused.

Run `pnpm --dir src-ui install --frozen-lockfile --ignore-scripts` then
`python3 scripts/ci/qualify_pi_recovery.py --with-ui` with Node 24 and .NET 10.
The managed recovery job requires seven named browser cases, no skips and
a passing UI replay. The process test kills the writer during staging and
during recovery of a published pair. The Pi #88 fixture wraps its offline
reply in a linked entry, kills the RPC writer after publication, then retires
a failed replacement. A temporary trace carries recovered messages, a
deliberately delayed event and exits into a real registry with mocked IPC.
No trace is uploaded. This does not qualify live providers, tool calls,
native WebView transport or cancellation in the assembled application.

## CF-3aa · Native IPC cancellation and restart

The same clean command now requires eight named cases plus the replay.
`NativeIpc_AbortPreservesCommittedTurnAcrossHostRestart` starts a separate
qualification host with production Program.cs framing. A .NET JSON-RPC
client spawns two panes against a synthetic committed branch. The fixture
holds the prompt response until abort, even if the fixed offline model
finishes first. Cancellation revokes the Pi receiver and rejects the
pending prompt. The sibling must still read the original three messages.

After shutdown a fresh browser must recover the same digest and journal.
A second host starts with the same verified fixture bytes and observes one
copy of the user and assistant pair. Only then does the test acknowledge.
This tests sidecar IPC. The packaged shell and WebView remain separate.

The RPC service now drains confirmed exits before returning from disposal.
All entries share a two-second registry budget inside the existing 20-second
desktop watchdog. UI exit delivery is independent. A blocked registry or
unconfirmed child retains startup recovery authority.
