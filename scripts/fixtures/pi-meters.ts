// Staged beside the actual migrated sources in a private qualification tree.
// Pi supplies its built-in modules. No SDK session or network provider.
import { createAssistantMessageEventStream } from "@earendil-works/pi-ai";
import { registerTokenMeter } from "./extensions/token-meter/index.ts";
import { registerCacheMeter } from "./extensions/cache-meter/index.ts";
import { resolveRuntimeProfile } from "./runtime/profile.ts";
import { profileMeters } from "./runtime/profile-meters.ts";

export default function (pi) {
  const id = process.env.FINGERTRAP_PROFILE_ID;
  const profile = resolveRuntimeProfile({
    version: 1, id, runtimeId: "pi-managed-candidate", credentialRefs: [],
  }, process.env.FT_FIXTURE_APP);
  if (profile.agentDir !== process.env.PI_CODING_AGENT_DIR || profile.homeDir !== process.env.HOME)
    throw new Error("unexpected meter profile");
  const binding = profileMeters(profile, "root", id === "disabled" ? undefined : id);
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
