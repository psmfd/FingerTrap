import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, relative, sep } from "node:path";
import { test } from "node:test";
import { resolveRuntimeProfile } from "../profile.js";

interface Fixture {
  runtimeId: string;
  workspace: string;
  sessionId: string;
  entries: { root: string; workspace: string; id: string; marker: string }[];
  cases: { profile: string | null; read: string | null; result: string }[];
}

const fixture = JSON.parse(readFileSync(
  new URL("../../contracts/session-isolation.v1.cases.json", import.meta.url), "utf8",
)) as Fixture;

test("session ownership survives rebuilding concurrent profile contexts", async () => {
  const app = join(tmpdir(), "synthetic-app");
  const directories = new Map<string, Fixture["entries"]>();
  for (const row of fixture.entries) {
    const entries = directories.get(row.root) ?? [];
    entries.push(row);
    directories.set(row.root, entries);
  }
  const list = async (id: string | null) => {
    let root = "operator";
    if (id !== null) {
      try {
        const profile = resolveRuntimeProfile({
          version: 1, id, runtimeId: fixture.runtimeId, credentialRefs: [],
        }, app);
        root = relative(app, profile.sessionsDir).split(sep).join("/");
      } catch (error) {
        assert(error instanceof Error && error.message === "invalid runtime profile id");
        return { read: null, result: "invalid-profile" };
      }
    }

    // Yield between selection and lookup to interleave the profile contexts.
    await Promise.resolve();
    const rows = directories.get(root);
    if (!rows) return { read: root, result: "missing-root" };
    const matches = rows.filter(row => row.workspace === fixture.workspace && row.id === fixture.sessionId);
    assert.equal(matches.length, 1);
    return { read: root, result: matches[0].marker };
  };

  for (const phase of ["initial", "restart"]) {
    const actual = await Promise.all(fixture.cases.map(c => list(c.profile)));
    assert.deepEqual(actual, fixture.cases.map(({ read, result }) => ({ read, result })), phase);
  }
});
