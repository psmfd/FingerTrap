import assert from "node:assert/strict";
import { existsSync, linkSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, unlinkSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { registerTokenMeter } from "../../extensions/token-meter/index.ts";
import { registerCacheMeter } from "../../extensions/cache-meter/index.ts";
import { profileMeters } from "../profile-meters.ts";
import { repositoryIdentity } from "../repository-identity.ts";
import { resolveRuntimeProfile, worktreeName, type RuntimeProfile } from "../profile.ts";

function profile(app: string, id: string) {
  return resolveRuntimeProfile({ version: 1, id, runtimeId: "pi-1", credentialRefs: [] }, app);
}

type Handler = (event: unknown, context: unknown) => unknown;

async function turn(owner: RuntimeProfile, tokens: number, config = owner.id) {
  const handlers = new Map<string, Handler[]>();
  const api = {
    registerFlag() {}, registerCommand() {}, registerTool() {},
    getFlag: () => false,
    on(kind: string, handler: Handler) {
      handlers.set(kind, [...(handlers.get(kind) ?? []), handler]);
    },
  };
  const binding = profileMeters(owner, "s-42", config);
  registerTokenMeter(api as never, binding);
  registerCacheMeter(api as never, binding);
  const ctx = { hasUI: false, sessionManager: { getSessionId: () => "s-42" } };
  for (const handler of handlers.get("session_start") ?? []) await handler({}, ctx);
  const message = { role: "assistant", model: "test", provider: "fixture", usage: { input: tokens, output: 1 } };
  for (const handler of handlers.get("message_end") ?? []) await handler({ message }, ctx);
}

test("two profiles meter the same session without touching operator storage", async () => {
  const app = mkdtempSync(join(tmpdir(), "ft-storage-"));
  const saved = { ...process.env };
  try {
    process.env.HOME = app;
    process.env.USERPROFILE = app;
    process.env.TOKEN_METER_SESSION = "foreign";
    process.env.TOKEN_METER_POLICY_TAG = "foreign";
    process.env.CACHE_METER_CONFIG = "foreign";
    delete process.env.TOKEN_METER_ENABLED;
    const before = { ...process.env };
    const pair = [profile(app, "alpha"), profile(app, "beta")];
    for (const owner of pair) {
      mkdirSync(owner.agentDir, { recursive: true });
      writeFileSync(join(owner.agentDir, "settings.json"), '{"extensionSettings":{"tokenMeter":{"enabled":true}}}');
    }
    await Promise.all(pair.map((owner, index) => turn(owner, index + 1)));
    for (const [index, owner] of pair.entries()) {
      for (const file of ["token-meter/sessions/s-42.jsonl", "cache-meter/turns.jsonl"]) {
        const raw = readFileSync(join(owner.extensionsDir, file), "utf8");
        assert.equal((JSON.parse(raw) as { input: number }).input, index + 1);
      }
    }
    for (const [index, owner] of pair.entries()) {
      const fresh = profileMeters(profile(app, owner.id), "s-42");
      const [row] = await fresh.readTokens();
      assert.equal(row.input, index + 1);
      assert.equal(row.policy, "untagged");
      assert.equal((JSON.parse(readFileSync(owner.cacheMeterFile, "utf8")) as {config: string}).config, owner.id);
    }
    const disabled = profile(app, "disabled");
    mkdirSync(disabled.agentDir, { recursive: true });
    process.env.TOKEN_METER_ENABLED = "1";
    await turn(disabled, 3, "");
    assert(!existsSync(disabled.extensionsDir));
    delete process.env.TOKEN_METER_ENABLED;
    assert.deepEqual({ ...process.env }, before);
    assert(!existsSync(join(app, ".pi")));
  } finally {
    for (const key of Object.keys(process.env)) if (!(key in saved)) delete process.env[key];
    Object.assign(process.env, saved);
    rmSync(app, { recursive: true, force: true });
  }
});

test("managed logs reject missing roots, bad session keys and linked destinations", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-meter-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const alpha = profile(app, "alpha");
  const beta = profile(app, "beta");
  const binding = profileMeters(alpha, "s-42");
  await assert.rejects(binding.enabled(), /ENOENT/u);
  assert.throws(() => profileMeters(alpha, "../s-42"), /invalid/u);
  assert.equal(worktreeName(alpha, "s-42"), "ft-5-alpha-s-42");
  assert.notEqual(worktreeName(profile(app, "a-b"), "c"), worktreeName(profile(app, "a"), "b-c"));
  mkdirSync(alpha.tokenSessionsDir, { recursive: true });
  mkdirSync(beta.agentDir, { recursive: true });
  writeFileSync(beta.settingsFile, "private");
  linkSync(beta.settingsFile, join(alpha.tokenSessionsDir, "s-42.jsonl"));
  await assert.rejects(binding.readTokens(), /invalid managed file/u);
  writeFileSync(alpha.settingsFile, '{"extensionSettings":{"tokenMeter":{"enabled":true}}}');
  await turn(alpha, 7);
  assert.equal(readFileSync(beta.settingsFile, "utf8"), "private");
  if (process.platform !== "win32") {
    symlinkSync(beta.agentDir, join(alpha.root, "repository-identities"));
    const repo = mkdirSync(join(app, "repo"), { recursive: true })!;
    await assert.rejects((await repositoryIdentity(alpha, repo)).current(), /invalid managed directory/u);
  }
});

test("explicit import pins one login per canonical repository and profile without changing the source", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-pins-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const repo = join(app, "repo");
  const other = join(app, "other");
  mkdirSync(repo);
  mkdirSync(other);
  const alpha = profile(app, "alpha");
  const beta = profile(app, "beta");
  for (const owner of [alpha, beta]) mkdirSync(owner.root, { recursive: true });
  const a = await repositoryIdentity(alpha, repo);
  const b = await repositoryIdentity(beta, repo);
  const file = ".gh-expected-identity";
  const source = join(repo, file);
  const raw = "# fixture\r\nfixture-one\r\nfixture-two\r\n";
  writeFileSync(source, raw);
  const untracked = () => Promise.resolve(true);
  await assert.rejects(a.preview(file, () => Promise.resolve(false)), /untracked/u);
  let tracked = false;
  const changedIndex = await a.preview(file, () => Promise.resolve(!tracked));
  tracked = true;
  await assert.rejects(changedIndex.confirm("fixture-one"), /untracked/u);
  const preview = await a.preview(file, untracked);
  assert.deepEqual(preview.candidates, ["fixture-one", "fixture-two"]);
  assert.equal(await a.current(), undefined);
  await assert.rejects(preview.confirm("unlisted"), /preview/u);
  writeFileSync(source, "changed");
  await assert.rejects(preview.confirm("fixture-one"), /preview/u);
  writeFileSync(source, raw);
  await (await a.preview(file, untracked)).confirm("fixture-one");
  assert.equal(await b.current(), undefined);
  await (await b.preview(file, untracked)).confirm("fixture-two");
  await assert.rejects(preview.confirm("fixture-two"), /EEXIST/u);
  assert.equal(await (await repositoryIdentity(profile(app, "alpha"), repo)).current(), "fixture-one");
  assert.equal(await b.current(), "fixture-two");
  assert.equal(await (await repositoryIdentity(alpha, other)).current(), undefined);
  assert.equal(readFileSync(source, "utf8"), raw);
  if (process.platform !== "win32") {
    const alias = join(app, "alias");
    symlinkSync(repo, alias);
    const viaAlias = await repositoryIdentity(alpha, alias);
    assert.equal(await viaAlias.current(), "fixture-one");
    unlinkSync(alias);
    symlinkSync(other, alias);
    await assert.rejects(viaAlias.current(), /selection changed/u);
  }
});
