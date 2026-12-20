import { join } from "node:path";
import { toJsonl as cacheLine } from "../extensions/cache-meter/record.ts";
import type { TurnRecord as CacheTurn } from "../extensions/cache-meter/types.ts";
import { toJsonl as tokenLine } from "../extensions/token-meter/record.ts";
import { parseSession } from "../extensions/token-meter/state.ts";
import type { TurnRecord as TokenTurn } from "../extensions/token-meter/types.ts";
import { isIdentifier, type RuntimeProfile } from "./profile.ts";
import { readLocal, requireProfile, writeProfile } from "./profile-files.ts";

/** One binding per host-selected root session, also passed explicitly to its children. */
export function profileMeters(profile: RuntimeProfile, sessionId: string, cacheConfig?: string) {
  if (!isIdentifier(sessionId)) throw new Error("invalid meter session");
  const file = join(profile.tokenSessionsDir, `${sessionId}.jsonl`);
  return Object.freeze({
    sessionId,
    cacheConfig: cacheConfig?.trim(),
    async enabled() {
      await requireProfile(profile);
      const raw = await readLocal(profile.root, profile.settingsFile, 1024 * 1024);
      if (raw === undefined) return false;
      const settings = JSON.parse(raw) as { extensionSettings?: { tokenMeter?: { enabled?: unknown } } };
      return settings?.extensionSettings?.tokenMeter?.enabled === true;
    },
    async readTokens() {
      await requireProfile(profile);
      return parseSession(await readLocal(profile.root, file, 16 * 1024 * 1024) ?? "");
    },
    appendToken: (record: TokenTurn) => writeProfile(profile, file, tokenLine(record), "append"),
    appendCache: (record: CacheTurn) => writeProfile(profile, profile.cacheMeterFile, cacheLine(record), "append"),
  });
}

export type ProfileMeters = ReturnType<typeof profileMeters>;
