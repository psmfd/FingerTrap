# CF-3f · Managed discovery on Apple Silicon

**Hold managed activation.** On 2026-12-21, the preserved Pi 1.3.0
candidate emitted two new-session callbacks for one direct RPC request.
The earlier [qualification](../pi-next/README.md) counted three extension
loads in total. That count is correct but cannot establish one callback
per generation. This result concerns the test candidate only. FingerTrap's
production v0.85.1-psmfd.1 pin remains unchanged.

| Exercise | Result |
| --- | --- |
| [Published test host](host.json) built from FingerTrap 9e56f1f | Alpha and beta ran concurrently. Both PTY and RPC passed startup, extension-command new session, reload, environment and storage checks. All children were reaped. |
| [Direct candidate](direct.json) | 14 of 18 passed. All four RPC cases failed only the lifecycle check. Direct PTY, CLI rejections and the local network control passed. |
| Discovery controls | No ambient extension ran, no synthetic local package import marker appeared and no helper invocation was observed. This tests these specific fixtures only. |

The four direct cases cover legacy migration inputs, poisoned configuration,
a linked project directory and current resource layout. Each produced
`load, startup, load, new, new, load, reload`. The host uses the probe's
`/ft-probe-new` command on both transports. Its RPC path does not send the
protocol's `new_session` request.

## Isolated reproduction and diagnosis

After the RPC hello in separate synthetic fixtures, send only
`{"id":"only","type":"new_session"}` or
`{"id":"only","type":"prompt","message":"/ft-probe-new"}`.
Wait for the correlated reply before closing stdin. Both succeeded.
The first emitted two new callbacks after a single new load, the second one.
This can run extension initialization twice even without duplicate imports.

The preserved source archive SHA-256 is
`7761ae59cb6d84c1e162d3d638f81816c66d3f75862e941432ea2d7a8e3bf40f`.
The archived and fork RPC files differ. The links below use the fork
revision. Its default branch at [5f1f1df](https://github.com/psmfd/pi/blob/5f1f1dfbacb508086ed9b68563c78c3aa1456d7c/packages/coding-agent/src/modes/rpc/rpc-mode.ts#L554-L560)
also retained both paths when checked on 2026-12-21.

In [rpc-mode.ts](https://github.com/psmfd/pi/blob/28741c97f9baf5649e8ad3ba1c996d7bbcb5abd2/packages/coding-agent/src/modes/rpc/rpc-mode.ts#L401-L412)
the RPC host registers a rebind callback. The runtime calls it during
[session replacement](https://github.com/psmfd/pi/blob/28741c97f9baf5649e8ad3ba1c996d7bbcb5abd2/packages/coding-agent/src/core/agent-session-runtime.ts#L187-L194).
The [new_session handler](https://github.com/psmfd/pi/blob/28741c97f9baf5649e8ad3ba1c996d7bbcb5abd2/packages/coding-agent/src/modes/rpc/rpc-mode.ts#L554-L560)
then binds again. Each binding [emits the start event](https://github.com/psmfd/pi/blob/28741c97f9baf5649e8ad3ba1c996d7bbcb5abd2/packages/coding-agent/src/core/agent-session.ts#L3308-L3310).

For the next fork candidate, verify a single owner for rebinding on
successful replacement and no rebind on cancellation. Require both matrices
to pass before accepting the candidate. Do not suppress duplicate events in
the harness. No changes to Pi, provider calls, SDK selection or production
launch were made here.

## Repeat the checks

Use the qualification scripts in this change and the maintained test
candidate from the [previous inventory](../pi-next/sidecar-local.json).
All 209 preserved runtime files matched that inventory excluding the generated
probe. Use an isolated export to avoid changing RID-independent lock files.
Set RUNTIME to the absolute path of the verified runtime directory.

```sh
python3 -B -m unittest discover -s scripts/tests -p 'test_*.py'
work=$(mktemp -d)
git archive 9e56f1f src-sidecar | tar -x -C "$work"
dotnet publish "$work/src-sidecar/tests/FingerTrap.Sidecar.Qualification" \
  -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -o "$work/host"
host="$work/host/FingerTrap.Sidecar.Qualification"
rev=28741c97f9baf5649e8ad3ba1c996d7bbcb5abd2
sha=901a10f67a06f04310f4d064e95f7e3e60ec523d253366731e077a239237407f
python3 -B scripts/qualify-managed-sidecar.py --host "$host" \
  --host-sha256 "$(shasum -a 256 "$host" | awk '{print $1}')" \
  --runtime "$RUNTIME" --binary-sha256 "$sha" --source-revision "$rev" --report "$work/host.json"
python3 -B scripts/qualify-pi-startup.py --binary "$RUNTIME/pi" \
  --sha256 "$sha" --source-revision "$rev" --report "$work/direct.json"
```

The last command exits 1 for this preserved candidate. The reports retain
fixture identities and lifecycle names. Temporary paths and prompt contents
are excluded from these checked-in results.
