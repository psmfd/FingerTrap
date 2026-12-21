import { join } from "node:path";
import { toJsonl as cacheLine } from "../extensions/cache-meter/record.ts";
import type { TurnRecord as CacheTurn } from "../extensions/cache-meter/types.ts";
import { toJsonl as tokenLine, usageSummary } from "../extensions/token-meter/record.ts";
import { parseSession } from "../extensions/token-meter/state.ts";
import type { TierMap, TurnRecord as TokenTurn } from "../extensions/token-meter/types.ts";
import { isIdentifier, type RuntimeProfile } from "./profile.ts";
import { localChunks, readLocal, requireProfile, writeProfile } from "./profile-files.ts";

// Bound individual records, not the whole session. Split on LF bytes so a
// multibyte character spanning two reads is only decoded once complete.
const maxRecordBytes = 16 * 1024 * 1024;

async function summarize(root: string, file: string, tiers?: TierMap) {
  const summary = usageSummary(tiers);
  const pending: Buffer[] = [];
  let length = 0;
  for await (const chunk of localChunks(root, file)) {
    let start = 0;
    while (start < chunk.length) {
      const newline = chunk.indexOf(10, start);
      const end = newline < 0 ? chunk.length : newline + 1;
      length += end - start;
      if (length > maxRecordBytes) {
        // Discard through LF without retaining an unbounded corrupt tail.
        pending.length = 0;
        if (newline < 0) break;
        length = 0;
        start = end;
        continue;
      }
      const part = chunk.subarray(start, end);
      if (newline < 0) {
        pending.push(part);
        break;
      }
      const line = pending.length ? Buffer.concat([...pending, part], length) : part;
      summary.add(parseSession(line.toString("utf8")));
      pending.length = 0;
      length = 0;
      start = end;
    }
  }
  if (pending.length) summary.add(parseSession(Buffer.concat(pending).toString("utf8")));
  return summary.totals();
}

/** One binding per host-selected root session, also passed explicitly to its children. */
export function profileMeters(profile: RuntimeProfile, sessionId: string, cacheConfig?: string) {
  if (!isIdentifier(sessionId)) throw new Error("invalid meter session");
  const file = join(profile.tokenSessionsDir, `${sessionId}.jsonl`);
  return Object.freeze({
    profileId: profile.id, runtimeId: profile.runtimeId,
    sessionId,
    cacheConfig: cacheConfig?.trim(),
    async enabled() {
      await requireProfile(profile);
      const raw = await readLocal(profile.root, profile.settingsFile, 1024 * 1024);
      if (raw === undefined) return false;
      const settings = JSON.parse(raw) as { extensionSettings?: { tokenMeter?: { enabled?: unknown } } };
      return settings?.extensionSettings?.tokenMeter?.enabled === true;
    },
    async readTokens(tiers?: TierMap) {
      await requireProfile(profile);
      return summarize(profile.root, file, tiers);
    },
    async appendToken(record: TokenTurn) {
      const line = tokenLine(record);
      if (Buffer.byteLength(line) > maxRecordBytes) throw new Error("meter record too large");
      await writeProfile(profile, file, line, "jsonl");
    },
    appendCache: (record: CacheTurn) => writeProfile(profile, profile.cacheMeterFile, cacheLine(record), "append"),
  });
}

export type ProfileMeters = ReturnType<typeof profileMeters> & {
  readonly inherited?: Readonly<{ enabled: boolean; policyTag: string }>;
};
