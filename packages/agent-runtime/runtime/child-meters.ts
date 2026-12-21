import { profileMeters, type ProfileMeters } from "./profile-meters.ts";
import type { RuntimeProfile } from "./profile.ts";

export const childMeterByteLimit = 16 * 1024;
const invalid = "invalid child meter snapshot";

/** Serialize a fresh childBinding(), never the profile, paths or operations. */
export function encodeChildMeters(binding: ProfileMeters): string {
  if (!binding.inherited) throw new Error(invalid);
  const { profileId, runtimeId, sessionId, cacheConfig } = binding;
  const { enabled, policyTag } = binding.inherited;
  const raw = JSON.stringify({
    version: 1, profileId, runtimeId, sessionId, enabled, policyTag, cacheConfig: cacheConfig ?? null,
  });
  if (Buffer.byteLength(raw) > childMeterByteLimit) throw new Error(invalid);
  return raw;
}

/** The host independently selects the child profile and root session.
 * This checks routing mistakes, not authenticity. Use a trusted channel. */
export function restoreChildMeters(profile: RuntimeProfile, sessionId: string, raw: string): ProfileMeters {
  if (typeof raw !== "string" || Buffer.byteLength(raw) > childMeterByteLimit) throw new Error(invalid);
  let data: unknown;
  try { data = JSON.parse(raw); }
  catch { throw new Error(invalid); }
  if (!data || typeof data !== "object" || Array.isArray(data)) throw new Error(invalid);
  const row = data as Record<string, unknown>;
  const fields = ["version", "profileId", "runtimeId", "sessionId", "enabled", "policyTag", "cacheConfig"];
  if (Object.keys(row).length !== fields.length || !fields.every(key => Object.hasOwn(row, key))
    || row.version !== 1 || row.profileId !== profile.id || row.runtimeId !== profile.runtimeId
    || row.sessionId !== sessionId || typeof row.enabled !== "boolean" || typeof row.policyTag !== "string"
    || (row.cacheConfig !== null && typeof row.cacheConfig !== "string")) throw new Error(invalid);
  return Object.freeze({
    ...profileMeters(profile, sessionId, row.cacheConfig ?? undefined),
    inherited: Object.freeze({ enabled: row.enabled, policyTag: row.policyTag }),
  });
}
