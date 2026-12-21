import { randomUUID } from "node:crypto";
import { constants } from "node:fs";
import { link, lstat, mkdir, open, unlink } from "node:fs/promises";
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

// Read only the initial file extent so an active writer cannot extend a scan.
export async function* localChunks(root: string, file: string, limit?: number): AsyncGenerator<Buffer> {
  let handle;
  try {
    await checkPath(root, file, false);
    handle = await open(file, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0));
  } catch (error) {
    if (missing(error)) return;
    throw error;
  }
  try {
    const stat = await handle.stat();
    if (!stat.isFile() || stat.nlink !== 1 || (limit !== undefined && stat.size > limit)) {
      throw new Error("invalid local file");
    }
    if (stat.size === 0) yield Buffer.alloc(0);
    let offset = 0;
    while (offset < stat.size) {
      const data = Buffer.alloc(Math.min(64 * 1024, stat.size - offset));
      const { bytesRead } = await handle.read(data, 0, data.length, offset);
      if (!bytesRead) throw new Error("truncated local file");
      offset += bytesRead;
      yield data.subarray(0, bytesRead);
    }
  } finally { await handle.close(); }
}

export async function readLocal(root: string, file: string, limit: number): Promise<string | undefined> {
  const chunks = [];
  for await (const chunk of localChunks(root, file, limit)) chunks.push(chunk);
  return chunks.length ? Buffer.concat(chunks).toString("utf8") : undefined;
}

export async function writeProfile(profile: RuntimeProfile, file: string, data: string, mode: "append" | "create") {
  await requireProfile(profile);
  await checkPath(profile.root, file, true);
  if (mode === "create") {
    // Publish only completed pins. link fails on collision, unlike rename.
    const staged = join(dirname(file), `.pin-${randomUUID()}.tmp`);
    const handle = await open(staged, "wx", 0o600);
    try {
      try {
        await handle.writeFile(data, "utf8");
        await handle.sync();
      } finally { await handle.close(); }
      await link(staged, file);
    } finally { await unlink(staged); }
    return;
  }

  const flags = constants.O_WRONLY | constants.O_CREAT | constants.O_APPEND | (constants.O_NOFOLLOW ?? 0);
  const handle = await open(file, flags, 0o600);
  try {
    const stat = await handle.stat();
    if (!stat.isFile() || stat.nlink !== 1) throw new Error("invalid managed file");
    await handle.writeFile(data, "utf8");
  } finally { await handle.close(); }
}
