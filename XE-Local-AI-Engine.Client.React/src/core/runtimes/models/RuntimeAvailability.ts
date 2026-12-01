import type { XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime } from "@/core/api/generated";

/** Whether a runtime serves models now, needs setting up in Settings first, or cannot run on this node at all. */
export type RuntimeAvailability = "ready" | "setup" | "unsupported";

/**
 * Ready is the setup state Ready (or an optional update on a working install). A runtime the engine does not install
 * (llama.cpp: it acquires its binary on first use) serves while NotInstalled, so only Unsupported holds it back.
 */
export function runtimeAvailability(runtime: Runtime): RuntimeAvailability {
	const state = runtime.setup?.state;
	if (state === "Unsupported") {
		return "unsupported";
	}
	if (state === undefined || state === "Ready" || state === "UpdateAvailable" || !runtime.canManage) {
		return "ready";
	}
	return "setup";
}
