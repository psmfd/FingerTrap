// Staged beside the actual migrated sources in a private qualification tree.
// Pi supplies its built-in modules. No SDK session or network provider.
import { dirname } from "node:path";
import { createAssistantMessageEventStream } from "@earendil-works/pi-ai";
import { registerTokenMeter } from "./extensions/token-meter/index.ts";
import { registerCacheMeter } from "./extensions/cache-meter/index.ts";
import { resolveRuntimeProfile } from "./runtime/profile.ts";
import { profileMeters } from "./runtime/profile-meters.ts";

export default function (pi) {
  const id = process.env.FINGERTRAP_PROFILE_ID;
  const direct = process.env.FT_FIXTURE_APP;
  const agent = process.env.PI_CODING_AGENT_DIR;
  const profile = resolveRuntimeProfile({
    version: 1, id, runtimeId: direct ? "pi-managed-candidate" : process.env.FINGERTRAP_RUNTIME_ID, credentialRefs: [],
  }, direct ?? dirname(dirname(dirname(agent))));
  if (profile.agentDir !== process.env.PI_CODING_AGENT_DIR || profile.homeDir !== process.env.HOME)
    throw new Error("unexpected meter profile");
  const binding = direct
    ? profileMeters(profile, "root", id === "disabled" ? undefined : id)
    : hostedBinding(pi, profile);
  registerTokenMeter(pi, binding);
  registerCacheMeter(pi, binding);

  const cost = { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 };
  pi.registerProvider("fixture", {
    baseUrl: "https://fixture.invalid", apiKey: "synthetic", api: "fixture-stream",
    models: [{ id, name: id, reasoning: false, input: ["text"], cost, contextWindow: 32000, maxTokens: 512 }],
    streamSimple(model) {
      const stream = createAssistantMessageEventStream();
      const input = id === "alpha" ? 11 : 22;
      const message = {
        role: "assistant", provider: model.provider, model: model.id, api: model.api,
        content: [{ type: "text", text: "fixture-" + id }], timestamp: Date.now(), stopReason: "stop",
        usage: { input, output: 2, cacheRead: 3, cacheWrite: 4, totalTokens: input + 9, cost: { ...cost, total: 0 } },
      };
      stream.push({ type: "start", partial: message });
      stream.push({ type: "done", reason: "stop", message });
      stream.end();
      return stream;
    },
  });
}

// The host rejects startup settings. Enable only these synthetic recordings
// and bind to Pi's actual root before the meter session_start handlers run.
function hostedBinding(pi, profile) {
  let current;
  pi.on("session_start", (_event, ctx) => {
    current = undefined;
    current = profileMeters(profile, ctx.sessionManager.getSessionId(), profile.id);
  });
  return {
    profileId: profile.id, runtimeId: profile.runtimeId, cacheConfig: profile.id,
    get sessionId() { return current.sessionId; },
    enabled: async () => true,
    readTokens: (tiers) => current.readTokens(tiers),
    appendToken: (row) => current.appendToken(row),
    appendCache: (row) => current.appendCache(row),
  };
}
