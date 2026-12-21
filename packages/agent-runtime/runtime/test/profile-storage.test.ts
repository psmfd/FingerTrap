import assert from "node:assert/strict";
import { promises as fs, existsSync, linkSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, symlinkSync, unlinkSync, writeFileSync } from "node:fs";
import { open } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { registerTokenMeter } from "../../extensions/token-meter/index.ts";
import { registerCacheMeter } from "../../extensions/cache-meter/index.ts";
import { writeProfile } from "../profile-files.ts";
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
      const [row] = (await fresh.readTokens()).models;
      assert.equal(row.input, index + 1);
      const log = join(owner.tokenSessionsDir, "s-42.jsonl");
      assert.equal((JSON.parse(readFileSync(log, "utf8")) as { policy: string }).policy, "untagged");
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
  let checks = 0;
  await assert.rejects(a.preview(file, () => Promise.resolve(++checks === 1)), /untracked/u);
  checks = 0;
  const duringConfirm = await a.preview(file, () => Promise.resolve(++checks < 4));
  await assert.rejects(duringConfirm.confirm("fixture-one"), /untracked/u);
  assert.equal(await a.current(), undefined);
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
  assert.deepEqual(await (await a.preview(file, untracked)).confirm("fixture-one"),
    { published: true, cleanupPending: false });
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

test("failed exclusive writes leave a retryable pin without removing append targets", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-retry-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const owner = profile(app, "alpha");
  mkdirSync(owner.agentDir, { recursive: true });
  const file = join(owner.identityDir, "pin.json");
  const handle = await open(join(app, "probe"), "wx");
  const prototype = Object.getPrototypeOf(handle) as typeof handle;
  await handle.close();
  const failure = t.mock.method(prototype, "writeFile", async function (this: typeof handle) {
    await this.write("partial");
    throw new Error("simulated ENOSPC");
  });
  await assert.rejects(writeProfile(owner, file, "pin", "create"), /ENOSPC/u);
  assert.deepEqual(readdirSync(owner.identityDir), []);
  writeFileSync(owner.settingsFile, "prior");
  await assert.rejects(writeProfile(owner, owner.settingsFile, "new", "append"), /ENOSPC/u);
  assert.equal(readFileSync(owner.settingsFile, "utf8"), "priorpartial");
  failure.mock.restore();
  await writeProfile(owner, file, "pin", "create");
  await assert.rejects(writeProfile(owner, file, "other", "create"), /EEXIST/u);
  assert.equal(readFileSync(file, "utf8"), "pin");
});

test("a repository rooted at the identity destination cannot receive pins", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-overlap-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const owner = profile(app, "alpha");
  mkdirSync(owner.identityDir, { recursive: true });
  await assert.rejects(repositoryIdentity(owner, owner.identityDir), /repository/u);
  await assert.rejects(repositoryIdentity(owner, app), /repository/u);
  assert.deepEqual(readdirSync(owner.identityDir), []);
});

test("managed summaries include turns on both sides of 16 MiB after restart", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-large-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const owner = profile(app, "alpha");
  mkdirSync(owner.tokenSessionsDir, { recursive: true });
  writeFileSync(owner.settingsFile, '{"extensionSettings":{"tokenMeter":{"enabled":true}}}');
  const log = join(owner.tokenSessionsDir, "s-42.jsonl");
  const line = JSON.stringify({ model: "test", provider: "fixture", input: 2, totalTokens: 2,
    policy: "a".repeat(8192) }) + "\n";
  writeFileSync(log, line.repeat(2048));
  await turn(owner, 7);
  const fresh = profileMeters(profile(app, "alpha"), "s-42");
  const report = await fresh.readTokens({ fixture: "local" });
  for (const totals of [report.models, report.providers, report.tiers]) {
    assert.equal(totals.length, 1);
    assert.equal(totals[0].turns, 2049);
    assert.equal(totals[0].totalTokens, 4104);
  }
  assert.equal(report.tiers[0].tier, "local");

  let start!: Handler;
  let command!: Handler;
  let tool!: (id: string, params: { verbose: boolean }) => Promise<{ content: { text: string }[] }>;
  let footer = "";
  let notification = "";
  const ctx = {
    hasUI: true,
    ui: {
      setStatus(_id: string, text: string) { footer = text; },
      notify(text: string) { notification = text; },
    },
  };
  registerTokenMeter({
    registerFlag() {},
    getFlag() { return undefined; },
    registerCommand(_name: string, spec: { handler: Handler }) { command = spec.handler; },
    registerTool(spec: { execute: typeof tool }) { tool = spec.execute; },
    on(name: string, handler: Handler) {
      if (name === "session_start") start = handler;
    },
  } as never, fresh);
  await start({}, ctx);
  assert.match(footer, /4k tok/u);
  await command("status", ctx);
  assert.match(notification, /4,104 total/u);
  assert.match((await tool("fixture", { verbose: true })).content[0].text, /2049 turns, 4,104 tokens/u);
});

test("an interrupted pin cleanup recovers only the matching staging link", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-recover-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const owner = profile(app, "alpha");
  mkdirSync(owner.root, { recursive: true });
  const repo = join(app, "repo");
  mkdirSync(repo);
  writeFileSync(join(repo, ".gh-expected-identity"), "fixture-one");
  const identity = await repositoryIdentity(owner, repo);
  const preview = await identity.preview(".gh-expected-identity", () => Promise.resolve(true));
  await preview.confirm("fixture-one");
  const pin = join(owner.identityDir, readdirSync(owner.identityDir)[0]);
  const staged = join(owner.identityDir, ".pin-00000000-0000-4000-8000-000000000001.tmp");
  linkSync(pin, staged);
  const reopened = await repositoryIdentity(owner, repo);
  assert.equal(await reopened.current(), "fixture-one");
  assert(!existsSync(staged));
  linkSync(pin, join(owner.identityDir, "unexpected"));
  await assert.rejects(reopened.current(), /invalid managed file/u);
});

test("an interrupted oversized token line cannot swallow subsequent turns", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-tail-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const owner = profile(app, "alpha");
  mkdirSync(owner.tokenSessionsDir, { recursive: true });
  writeFileSync(owner.settingsFile, '{"extensionSettings":{"tokenMeter":{"enabled":true}}}');
  const first = '{"model":"test","totalTokens":5}\n';
  const log = join(owner.tokenSessionsDir, "s-42.jsonl");
  writeFileSync(log, first + "x".repeat(16 * 1024 * 1024 - 1));
  await turn(owner, 7);
  const summary = await profileMeters(owner, "s-42").readTokens();
  assert.equal(summary.models[0].totalTokens, 13);
  assert.equal(summary.models[0].turns, 2);
  // An already damaged complete line must not suppress the next intact one.
  writeFileSync(log, first + "x".repeat(16 * 1024 * 1024 + 1) + "\n" + first);
  assert.equal((await profileMeters(owner, "s-42").readTokens()).models[0].totalTokens, 10);
});

test("managed child registrations snapshot the parent's effective switch and tag", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-child-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const owner = profile(app, "alpha");
  mkdirSync(owner.agentDir, { recursive: true });
  const binding = profileMeters(owner, "s-42");
  const ctx = { hasUI: false, ui: { notify() {} } };
  async function register(selected = binding, flag = false) {
    let command!: Handler;
    const handlers = new Map<string, Handler>();
    const controller = registerTokenMeter({
      registerFlag() {}, registerTool() {}, getFlag: () => flag,
      registerCommand(_name: string, spec: { handler: Handler }) { command = spec.handler; },
      on(name: string, handler: Handler) { handlers.set(name, handler); },
    } as never, selected);
    await handlers.get("session_start")!({}, ctx);
    return {
      childBinding: controller.childBinding,
      command: (value: string) => command(value, ctx),
      turn: () => handlers.get("message_end")!({ message: { role: "assistant", model: "test" } }, ctx),
    };
  }
  const parent = await register();
  await parent.command("on");
  await parent.command("policy root-tag");
  const child = await register(parent.childBinding());
  await parent.command("off");
  writeFileSync(owner.settingsFile, '{"extensionSettings":{"tokenMeter":{"enabled":true}}}');
  const disabled = await register(parent.childBinding());
  await disabled.turn();
  await child.turn();
  const raw = readFileSync(join(owner.tokenSessionsDir, "s-42.jsonl"), "utf8");
  assert.equal((JSON.parse(raw) as { policy: string }).policy, "root-tag");
  const flagged = await register(parent.childBinding(), true);
  await flagged.turn();
  const updated = readFileSync(join(owner.tokenSessionsDir, "s-42.jsonl"), "utf8");
  assert.equal(updated.trim().split("\n").length, 2);
  assert.equal(parent.childBinding().inherited?.enabled, false);
});

test("a root flag bypasses malformed settings and the disabled default stays inert", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-flag-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const owner = profile(app, "alpha");
  mkdirSync(owner.agentDir, { recursive: true });
  writeFileSync(owner.settingsFile, "{");
  const binding = profileMeters(owner, "s-42");
  for (const flag of [true, false]) {
    let start!: Handler;
    const controller = registerTokenMeter({
      registerFlag() {}, registerTool() {}, registerCommand() {}, getFlag: () => flag,
      on(name: string, handler: Handler) { if (name === "session_start") start = handler; },
    } as never, binding);
    await start({}, { hasUI: false });
    assert.equal(controller.childBinding().inherited?.enabled, flag);
  }
});

test("failed staging cleanup reports a published pin and allows recovery", async t => {
  const app = mkdtempSync(join(tmpdir(), "ft-published-"));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const owner = profile(app, "alpha");
  mkdirSync(owner.root, { recursive: true });
  const repo = join(app, "repo");
  mkdirSync(repo);
  writeFileSync(join(repo, ".gh-expected-identity"), "fixture-one");
  const identity = await repositoryIdentity(owner, repo);
  const preview = await identity.preview(".gh-expected-identity", () => Promise.resolve(true));
  const cleanup = t.mock.method(fs, "unlink", () => Promise.reject(new Error("simulated EACCES")));
  try {
    assert.deepEqual(await preview.confirm("fixture-one"), { published: true, cleanupPending: true });
  } finally {
    cleanup.mock.restore();
  }
  assert.equal(await identity.current(), "fixture-one");
  assert.equal(readdirSync(owner.identityDir).length, 1);
});
