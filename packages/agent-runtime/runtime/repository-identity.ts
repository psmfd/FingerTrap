import { createHash } from "node:crypto";
import { realpath, stat } from "node:fs/promises";
import { isAbsolute, join, relative, sep } from "node:path";
import type { RuntimeProfile } from "./profile.ts";
import { readLocal, requireProfile, writeProfile } from "./profile-files.ts";

type LegacyPin = ".gh-expected-identity" | ".pi/expected-identity";
type UntrackedCheck = (repository: string, source: LegacyPin) => Promise<boolean>;

function login(value: unknown): string {
  if (typeof value !== "string" || value.length > 39 || !/^[A-Za-z0-9-]+$/u.test(value)
    || value.startsWith("-") || value.endsWith("-") || value.includes("--")) {
    throw new Error("invalid identity pin");
  }
  return value;
}

/** The trusted host supplies the repository root and checks Git index membership.
 * No implicit pin discovery, Git process, credential lookup or project write. */
export async function repositoryIdentity(profile: RuntimeProfile, root: string) {
  if (!isAbsolute(root)) throw new Error("absolute repository root required");
  const repository = await realpath(root);
  if (!(await stat(repository)).isDirectory()) throw new Error("invalid repository root");
  await requireProfile(profile);
  const location = relative(repository, await realpath(profile.root));
  if (!isAbsolute(location) && location !== ".." && !location.startsWith(`..${sep}`)) {
    throw new Error("profile cannot be inside the repository");
  }
  const key = createHash("sha256").update(repository).digest("hex");
  const file = join(profile.identityDir, `${key}.json`);

  async function verifyRepository() {
    if (await realpath(root) !== repository) throw new Error("repository selection changed");
  }

  async function current(): Promise<string | undefined> {
    await verifyRepository();
    await requireProfile(profile);
    const raw = await readLocal(profile.root, file, 4096);
    if (raw === undefined) return undefined;
    const pin = JSON.parse(raw) as Record<string, unknown>;
    if (pin?.version !== 1 || pin.profile !== profile.id || pin.repository !== key) {
      throw new Error("identity scope mismatch");
    }
    return login(pin.login);
  }

  async function preview(source: LegacyPin, isUntracked: UntrackedCheck) {
    if (source !== ".gh-expected-identity" && source !== ".pi/expected-identity") {
      throw new Error("unsupported legacy identity file");
    }
    async function readPin() {
      await verifyRepository();
      if (await isUntracked(repository, source) !== true) {
        throw new Error("expected an untracked identity file in the selected repository");
      }
      const raw = await readLocal(repository, join(repository, source), 4096);
      if (!raw) throw new Error("legacy identity file is missing or empty");
      return raw;
    }

    const snapshot = await readPin();
    const candidates = snapshot.split(/\r?\n/u).map(line => line.trim())
      .filter(line => line && !line.startsWith("#")).map(login);
    if (!candidates.length) throw new Error("no identity to preview");
    return Object.freeze({
      repository, profile: profile.id, source, candidates: Object.freeze(candidates),
      async confirm(selected: string) {
        if (!candidates.includes(selected) || await readPin() !== snapshot) {
          throw new Error("identity preview no longer matches");
        }
        const pin = { version: 1, profile: profile.id, repository: key, login: selected };
        await writeProfile(profile, file, JSON.stringify(pin) + "\n", "create");
      },
    });
  }

  return Object.freeze({ current, preview });
}
