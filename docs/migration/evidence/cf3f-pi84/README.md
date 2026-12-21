# CF-3f · Pi RPC replacement verification

[Pi #84](https://github.com/psmfd/pi/pull/84) passed both local Apple Silicon
qualification suites on 2026-12-21. The [earlier run](../cf3f-discovery/README.md)
remains the regression baseline. This evidence covers the tested binary only.

| Check | Outcome |
| --- | --- |
| [Direct qualification](direct.json) | 18/18 passed, previously 14/18. The only changed check in each of the four direct RPC cases was oneExtensionPerGeneration. |
| [Sidecar qualification](host.json) | Both concurrent profiles passed PTY and RPC, including shutdown and child reaping. The profile results matched the previous run. |
| Focused Pi tests | 50/50 passed across ten files on Node 24.17.0 including the built CLI dialog and source CLI replacement tests. |
| Inventory | The executable changed. All 208 supporting files and the generated probe matched the earlier inventory. |

The expected sequence was `load, startup, load, new, load, reload`.
It appeared in all five direct lifecycle traces and all four hosted traces.
The source CLI regression also covers cancellation, switch, fork and clone.
Managed mode still rejects unsupported operations.

## Reproduction

Use [Pi commit e1ce50293](https://github.com/psmfd/pi/commit/e1ce502930a5f59c7a4a60d19b27076da5a290ae)
with locked dependencies installed via `npm ci --ignore-scripts`. Hydrate
the preserved 1.3.0 pi-ai provider data, including its hidden manifest,
using the fork's offline build instructions. Run the following in a fresh
worktree with the verified Bun 1.3.14 compiler on PATH.

```sh
npm_config_offline=true COPYFILE_DISABLE=1 bash scripts/build-binaries.sh \
  --skip-install --offline-model-data --platform darwin-arm64 --out "$PWD/candidate"
```

Use the [same qualification commands](../cf3f-discovery/README.md#repeat-the-checks)
with the scripts from FingerTrap d5917bf, test host from 9e56f1f,
RUNTIME pointing to candidate/darwin-arm64 and the Pi revision and
executable digest below. For a rebuild, verify its own digest before
testing. Archive timestamps can vary.

| Input or output | SHA-256 or Git revision |
| --- | --- |
| Pi revision | `e1ce502930a5f59c7a4a60d19b27076da5a290ae` |
| Bun compiler archive | `603d327a393c32fec5d9e7165c5f57afc28f1c84ef85593448870ccc41bda636` |
| pi-ai model data archive | `5343e1639bf343bdc3344df3ad6c31c05a50b68bad07ac6bce10890d4b6b8a61` |
| Executable | `5c1390da04472de693b8291c6c7569d64dc429d671f2b8c123017bc414139171` |
| Local darwin-arm64 archive | `a7cf7cc3b04a4f1df97d9673a809ea9f211b137319536f6475a8e99b24d1343e` |

No release, app installation, production pin change, live provider access,
managed activation or SDK selection was performed. A changed candidate
requires a new run.
