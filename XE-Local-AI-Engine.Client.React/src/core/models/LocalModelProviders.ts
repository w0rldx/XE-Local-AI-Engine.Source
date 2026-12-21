// Provider tags the local-models catalog stamps on its entries (backend `LocalModelProviders`) and the runtime ids it
// stamps on the node's own models (backend `RuntimeIds`). Only the ones the client actually branches on live here; they
// sit in core/ because several features — the chat picker, the model store page, the landing page — have to agree on the
// same string.

/**
 * The single multiplexer provider serving every operator-registered external OpenAI-compatible endpoint.
 *
 * One tag covers all connections, which is why the per-connection identity travels separately (in
 * `externalConnectionId`). Entries carrying it are catalog registrations, not files in this node's model store.
 */
export const EXTERNAL_PROVIDER = "external";
export const EXTERNAL_MODEL_ID_PREFIX = "ext:";

/**
 * The one provider serving every model this node runs on its own runtimes (backend `LocalModelProviders.Engine`). Which
 * runtime serves an entry travels separately, in `runtimeId`; its id is `rt:{runtimeId}/{artifactKey}`.
 */
export const ENGINE_PROVIDER = "engine";

/** The llama.cpp runtime serving installed GGUF models (backend `RuntimeIds.LlamaCpp`). */
export const LLAMACPP_RUNTIME_ID = "llamacpp";

/** The opt-in Strata runtime for qualified local GGUFs. */
export const STRATA_RUNTIME_ID = "strata";

/** The managed vLLM runtime (backend `RuntimeIds.Vllm`). */
export const VLLM_RUNTIME_ID = "vllm";

// Product names of the node's runtimes, for a surface that has not read `GET runtimes` yet (or has no reason to); an
// unknown runtime shows its id. The node's own `displayName` wins wherever it is at hand.
const KNOWN_RUNTIME_NAMES: Readonly<Record<string, string>> = {
	[LLAMACPP_RUNTIME_ID]: "llama.cpp",
	[VLLM_RUNTIME_ID]: "vLLM",
	[STRATA_RUNTIME_ID]: "Strata",
};

/** A runtime's product name: the node's display name when given, else the known name, else the id. */
export function runtimeDisplayName(runtimeId: string, displayName?: string | null): string {
	return displayName?.trim() || KNOWN_RUNTIME_NAMES[runtimeId] || runtimeId;
}
