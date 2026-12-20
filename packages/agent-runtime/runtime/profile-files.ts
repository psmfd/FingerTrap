import { constants } from "node:fs";
import { lstat, mkdir, open } from "node:fs/promises";
import { dirname, isAbsolute, join, relative, sep } from "node:path";
import type { RuntimeProfile } from "./profile.ts";

function missing(error: unknown): boolean {
  return error instanceof Error && "code" in error && error.code === "ENOENT";
}

// The host supplies stable, private directories. Never create a missing
// profile or follow an existing link to state belonging to another profile.
async function directory(path: string, create: boolean): Promise<void> {
  if (create) {
    try { await mkdir(path, { mode: 0o700 }); }
    catch (error) {
      if (!(error instanceof Error && "code" in error && error.code === "EEXIST")) throw error;
    }
  }
  if (!(await lstat(path)).isDirectory()) throw new Error("invalid managed directory");
}

async function checkPath(root: string, file: string, create: boolean): Promise<void> {
  const local = relative(root, file);
  const parts = local.split(sep);
  if (!isAbsolute(root) || parts.includes("..") || isAbsolute(local) || !parts.at(-1)) {
    throw new Error("invalid managed path");
  }
  let current = root;
  for (const part of parts.slice(0, -1)) {
    current = join(current, part);
    await directory(current, create);
  }
  const info = await lstat(file).catch((error: unknown) => {
    if (!missing(error)) throw error;
  });
  if (info && (!info.isFile() || info.nlink !== 1)) throw new Error("invalid managed file");
}

export async function requireProfile(profile: RuntimeProfile): Promise<void> {
  const profiles = dirname(profile.root);
  await directory(dirname(profiles), false);
  await directory(profiles, false);
  await directory(profile.root, false);
}

export async function readLocal(root: string, file: string, limit: number): Promise<string | undefined> {
  try {
    await checkPath(root, file, false);
    const handle = await open(file, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0));
    try {
      const stat = await handle.stat();
      if (!stat.isFile() || stat.nlink !== 1 || stat.size > limit) throw new Error("invalid local file");
      const data = Buffer.alloc(stat.size);
      let offset = 0;
      while (offset < data.length) {
        const { bytesRead } = await handle.read(data, offset, data.length - offset, offset);
        if (!bytesRead) throw new Error("truncated local file");
        offset += bytesRead;
      }
      return data.toString("utf8");
    } finally { await handle.close(); }
  } catch (error) {
    if (missing(error)) return undefined;
    throw error;
  }
}

export async function writeProfile(profile: RuntimeProfile, file: string, data: string, mode: "append" | "create") {
  await requireProfile(profile);
  await checkPath(profile.root, file, true);
  const flags = constants.O_WRONLY | constants.O_CREAT | (constants.O_NOFOLLOW ?? 0)
    | (mode === "append" ? constants.O_APPEND : constants.O_EXCL);
  const handle = await open(file, flags, 0o600);
  try {
    const stat = await handle.stat();
    if (!stat.isFile() || stat.nlink !== 1) throw new Error("invalid managed file");
    await handle.writeFile(data, "utf8");
  } finally { await handle.close(); }
}
