# FingerTrap agent runtime

Private TypeScript package for source migrating from pi_config under
[ADR-0034](../../adrs/0034-own-agent-runtime-and-retire-pi-config.md).
M1a contains token-meter and cache-meter. The app does not load this package,
and it has no Pi package registration, entry point, or installer integration.
Managed activation waits for [#201](https://github.com/psmfd/FingerTrap/issues/201)
and runtime qualification.
The authored [profile contract helper](runtime/profile.ts) validates profile
definitions and projects paths under ADR-0035. The named meter registration functions
accept [profile storage](runtime/profile-meters.ts) for controlled tests.
The default exports retain the legacy behavior.

## Develop and verify

Use Node.js 22.19+ and pnpm 10.34.5. From this directory:

```sh
pnpm install --frozen-lockfile
pnpm check:provenance
pnpm lint
pnpm typecheck
pnpm test
```

The package-local `.npmrc` disables dependency lifecycle scripts. Dependencies
and integrity hashes are recorded in `pnpm-lock.yaml`; no global install,
source-repo node_modules link, or home-cache helper is used.
`@earendil-works/pi-coding-agent@1.10.0` supplies **development types only**.
The runtime imports TypeBox and Node builtins; it does not create an SDK
session. These npm types do not establish equivalence with the patched Pi
executable or change FingerTrap's `v0.85.1-psmfd.1` runtime selection.
The pnpm overrides are scoped to this exact development package because it
pins vulnerable minimatch and semver patches. Review both overrides at the
next types update and remove them when the upstream pins pass the audit.

`pnpm test` runs the suites explicitly registered in
[import-slices.json](import-slices.json): all six inherited `node:test` files,
the shared profile contract tests and the manifest-verifier regression tests.
It validates file/suite completeness before starting child processes with
an isolated home and temporary storage. Provider credentials, Pi configuration,
meter environment variables, and `NODE_OPTIONS` are not inherited. Temporary
files are removed after the run, including scratch files from inherited tests.
This is test isolation, not a security sandbox for arbitrary extensions.

## Components and contracts

| Component | Retained behavior | Remaining activation gate |
| --- | --- | --- |
| [token-meter](extensions/token-meter/README.md) | Per-session JSONL usage, model/provider/tier/policy aggregation, enabled-only child environment propagation, optional UI status and `token_usage` | Qualify explicit meter bindings in the selected runtime and its children |
| [cache-meter](extensions/cache-meter/README.md) | Config-gated observational JSONL recorder, provider attribution, optional status | Qualify explicit cache configuration and child propagation |
| [profile contract](runtime/profile.ts) | Validated definition, explicit root, common C#/TypeScript fixtures | Launcher verification and all-consumer integration; no filesystem authority from path projection alone |

Managed tests bind both meters to a host-selected profile and root session.
The named registration functions require an explicit binding. They reuse
the original record builders and JSONL schemas, ignore ambient meter
variables and never export them. At each child launch the host calls
`childBinding()` on the token registration to snapshot the current switch
and policy tag for that session. An explicit child `--token-meter` flag
can enable recording even if its parent is off. The explicit flag takes
precedence over settings, and unreadable defaults leave metering off.
For a process boundary, [encodeChildMeters](runtime/child-meters.ts) takes
that fresh binding. Its v1 JSON contains only profile, runtime and root
session IDs, the token switch, policy tag and optional cache label. Labels
must be non-secret. The receiving host must cap input at 16 KiB and supply
its own trusted profile and root session to restoreChildMeters. Matching IDs
catch routing mistakes. They cannot authenticate a sender or distinguish
two application roots with the same IDs.

The [worker fixture](runtime/test/meter-worker.ts) uses a dedicated stdin
pipe, a fixed Node module and a replacement environment. It exercises
both registrations with synthetic events. No Pi child launch, runtime
artifact verification, provider access or production transport is implied.

Profile settings reads have a 1 MiB limit
and token summaries scan the initial log extent in 64 KiB chunks. The
16 MiB limit applies to each token JSONL record on both append and read.
New appends delimit a torn final line. Reports skip malformed or oversized
lines and continue from the next record. Reports
retain the current record and totals per distinct group. Profile roots
must already exist.
The host must supply stable, private directories. Link and file-type checks
do not guarantee containment against concurrent directory replacement.

[Repository identity](runtime/repository-identity.ts) keys each pin by
profile and canonical repository root. No pin means no identity. Only a
host-requested preview reads a legacy file. The host must confirm the file
is untracked before and after each read at preview and confirmation.
These checks detect a file that becomes tracked and stays tracked. The
host must keep the Git index stable during each operation to exclude
transient changes and changes between verification and publication.
The helper accepts one login
per line and ignores blank lines and whole-line comments. Confirmation
selects one previewed login and checks the destination against the repository.
A private temporary file is written and synced before exclusive publication
via a same-directory hard link. Filesystems without hard links fail closed.
After interruption, pin access removes a remaining staging link only when
its private name, device and inode match the two-link pin. Other linked
files are rejected. Successful confirmation returns `published: true`.
If `cleanupPending` is true, the pin was saved. The host should report
pending cleanup and recheck with `current()` instead of retrying creation.
It never overwrites existing pins or modifies project files. Production
Git index verification, operator confirmation UI and guard integration
remain unwired.

Native dashboards, the legacy shell analysis helpers, prefill-meter, subagent
hosting, and SDK-worker adoption are outside this import.

## Provenance and changes

[import-slices.json](import-slices.json) is the reviewed per-slice allowlist:
source identities, exact files/blobs, inherited suites and authored suites.
[provenance.json](provenance.json) schema v2 records each selected file's
slice/source identity, local transformations, destination SHA-256 and any
separately reviewed patch-source identities. It also inventories authored files.
There are currently 20 imported files in the original M1a slice.
The [candidate manifest](../../docs/migration/first-import.json) remains the
original selection. `pnpm check:provenance` verifies imported file integrity
without requiring private repository access; it is not a source attestation.
When editing an imported file, review and update its transformation description
and digest in the same change.

The verifier checks every package file outside root `node_modules` against
the imported/authored inventory. It rejects missing/unaccounted files,
duplicate or escaped paths, symlinks, inconsistent source/patch identities
and omitted test suites. Tests currently use `.test.ts` or `.test.mjs`; another
`.test.*` suffix requires an explicit runner change. Installed dependencies
are verified by the frozen pnpm lock, not by this source-file inventory.
Adding a slice requires its actual dependency/test closure and activation
disposition to be reviewed in the migration records before changing these
manifests. Source import does not register extensions with Pi.

The original MIT notice is retained in [LICENSE](LICENSE). Extension READMEs
were rewritten for this package; implementation comments now identify legacy
contracts. Two tests received platform-portability changes without changing
their behavioral assertions. Package tooling and CI integration are authored
in FingerTrap. Unqualified historical issue/ADR numbers in imported comments
refer to pi_config, not FingerTrap.

Content review and secret scanning are recorded in the
[M1a import report](../../docs/migration/m1a-import.md). Passing package checks
does not qualify a managed runtime, provider login, native approval, or a
published distribution. The remaining migration work stays in
[#200](https://github.com/psmfd/FingerTrap/issues/200).
