import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";
import { registerTokenMeter } from "../../extensions/token-meter/index.ts";
import { encodeChildMeters, restoreChildMeters } from "../child-meters.ts";
import { profileMeters } from "../profile-meters.ts";
import { resolveRuntimeProfile, type RuntimeProfile } from "../profile.ts";

function select(app: string, id: string) {
  return resolveRuntimeProfile({ version: 1, id, runtimeId: "pi-1", credentialRefs: [] }, app);
}

async function snapshot(owner: RuntimeProfile) {
  type Handler = (arg: string, ctx: unknown) => Promise<void>;
  let command!: Handler;
  const controller = registerTokenMeter({
    registerFlag() {}, registerTool() {}, on() {},
    registerCommand(_name: string, spec: { handler: Handler }) { command = spec.handler; },
  } as never, profileMeters(owner, "root", owner.id));
  const ctx = { hasUI: false, ui: { notify() {} } };
  await command("on", ctx);
  await command("policy tag-" + owner.id, ctx);
  return encodeChildMeters(controller.childBinding());
}

test("child snapshots carry only scoped meter state", async () => {
  const app = join(tmpdir(), "missing-app");
  const owner = select(app, "alpha");
  const raw = await snapshot(owner);
  const data = JSON.parse(raw) as Record<string, unknown>;
  assert.deepEqual(data, {
    version: 1, profileId: "alpha", runtimeId: "pi-1", sessionId: "root",
    enabled: true, policyTag: "tag-alpha", cacheConfig: "alpha",
  });
  for (const change of [
    { version: 2 }, { profileId: "beta" }, { runtimeId: "other" }, { sessionId: "other" },
    { enabled: 1 }, { policyTag: null }, { cacheConfig: [] }, { root: app },
  ]) {
    assert.throws(() => restoreChildMeters(owner, "root", JSON.stringify({ ...data, ...change })));
  }
  for (const invalid of ["{", "null", "[]", " ".repeat(65536) + raw]) {
    assert.throws(() => restoreChildMeters(owner, "root", invalid));
  }
  const base = profileMeters(owner, "root");
  assert.throws(() => encodeChildMeters(base));
  const disabled = { ...base, inherited: { enabled: false, policyTag: "paused" } };
  const restored = restoreChildMeters(owner, "root", encodeChildMeters(disabled));
  assert.deepEqual(restored.inherited, disabled.inherited);
  assert.equal(restored.cacheConfig, undefined);
  assert.throws(() => encodeChildMeters({
    ...base, inherited: { enabled: true, policyTag: "é".repeat(8192) },
  }));
});

// A test-only Node executable and fixed module stand in for a qualified host.
async function launch(app: string, owner: RuntimeProfile, raw: string) {
  const env: NodeJS.ProcessEnv = {
    HOME: owner.homeDir, USERPROFILE: owner.homeDir, TMPDIR: owner.tempDir,
    TEMP: owner.tempDir, TMP: owner.tempDir, XDG_CACHE_HOME: owner.cacheDir,
    PI_CODING_AGENT_DIR: owner.agentDir, PI_CODING_AGENT_SESSION_DIR: owner.sessionsDir,
    FINGERTRAP_PROFILE_ID: owner.id, FINGERTRAP_RUNTIME_ID: owner.runtimeId,
  };
  if (process.platform === "win32") env.SystemRoot = process.env.SystemRoot;
  const run = promisify(execFile)(process.execPath, [
    "--import", import.meta.resolve("tsx"), fileURLToPath(new URL("./meter-worker.ts", import.meta.url)),
    app, owner.id,
  ], { cwd: join(app, "workspace " + owner.id), env, timeout: 15000 });
  run.child.stdin!.end(raw);
  await run;
}

test("concurrent child meters reject cross-profile input and survive restart", async t => {
  const app = realpathSync(mkdtempSync(join(tmpdir(), "ft-child-")));
  t.after(() => rmSync(app, { recursive: true, force: true }));
  const a = select(app, "alpha");
  const b = select(app, "beta");
  for (const owner of [a, b]) {
    for (const dir of [owner.homeDir, owner.tempDir, owner.sessionsDir, join(app, "workspace " + owner.id)]) {
      mkdirSync(dir, { recursive: true });
    }
  }
  const first = await snapshot(a);
  const second = await snapshot(b);
  const keys = ["TOKEN_METER_SESSION", "CACHE_METER_CONFIG", "OPENAI_API_KEY"];
  const saved = keys.map(key => [key, process.env[key]] as const);
  try {
    for (const key of keys) process.env[key] = "operator-fixture";
    const results = await Promise.allSettled([launch(app, a, second), launch(app, b, second)]);
    assert.equal(results[0].status, "rejected");
    if (results[0].status === "rejected") assert.match(String(results[0].reason), /invalid child meter snapshot/u);
    if (results[1].status === "rejected") throw results[1].reason;
    assert(!existsSync(a.extensionsDir));
    const restarted = await Promise.allSettled([launch(app, a, first), launch(app, b, second)]);
    for (const result of restarted) if (result.status === "rejected") throw result.reason;
  } finally {
    for (const [key, value] of saved) {
      if (value === undefined) delete process.env[key];
      else process.env[key] = value;
    }
  }
  for (const [owner, count] of [[a, 1], [b, 2]] as const) {
    const fresh = profileMeters(select(app, owner.id), "root");
    assert.equal((await fresh.readTokens()).models[0].input, count);
    for (const [file, key, expected] of [
      [join(owner.tokenSessionsDir, "root.jsonl"), "policy", "tag-" + owner.id],
      [owner.cacheMeterFile, "config", owner.id],
    ] as const) {
      const rows = readFileSync(file, "utf8").trim().split("\n");
      assert.equal(rows.length, count);
      for (const row of rows) assert.equal((JSON.parse(row) as Record<string, unknown>)[key], expected);
    }
    assert(!existsSync(join(owner.homeDir, ".pi")));
  }
});
