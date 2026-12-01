import { EXTERNAL_PROVIDER, LLAMACPP_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import type { ModelOption } from "@/core/models/ModelOption";
import type { ReasoningEffort } from "@/features/chat/models/ChatModels";
import { binaryReasoningEfforts, codexReasoningEfforts, reasoningEfforts } from "@/features/chat/stores/NodeChatPreferencesStore";

// Which reasoning-effort vocabulary the composer offers for the active model. Lives beside the page rather than in it
// (like shouldFetchLocalModelDetails) so the rule is unit-testable without rendering the chat.
//
// - Cloud (Codex) models get the full OpenAI Responses vocabulary: none/minimal/low/medium/high/xhigh. "minimal" and
//   "xhigh" are Codex-only and must NEVER be offered for a local model.
// - A model advertising the `thinking` capability gets the graded set: none/low/medium/high.
// - Everything else (native-reasoning, non-thinking, the local default) gets binary On/Off: on/none. "On"
//   omits `think` so a model that reasons by default runs its built-in reasoning; "Off" sends think:false.
//
// NATIVE-reasoning models (harmony/gpt-oss, `isNativeReasoningModel`) belong in the BINARY bucket on purpose and are
// deliberately absent from the graded branch. They reason on a template-baked channel with no graded switch, so
// none/low/medium/high would be a menu whose levels do nothing — and routing them through the graded path would send
// an `enable_thinking=false` their template has no kwarg for, breaking reasoning-off outright. Their capability is
// surfaced by the picker BADGE instead.
//
// An externally served model that reasons but declared no graded effort joins that same binary bucket, for the same
// reason: its endpoint ignores `reasoning_effort`. Only an external connection declares the field at all — every
// other provider reports null, which arrives here as undefined and leaves the graded path exactly as it was.
//
// An externally served model, or one of the node's runtimes other than llama.cpp (vLLM), that declares no reasoning gets
// NO vocabulary: the composer hides the control and sends "none". Those clients send no reasoning field for "on" or
// "none" alike, so "On" was a switch that did nothing and stamped "Reasoning: On" on turns that never reasoned. A
// llama.cpp model keeps On/Off even without the capability, because a GGUF template can reason by default without
// advertising it.
export function resolveAvailableReasoningEfforts(option: ModelOption | undefined): ReasoningEffort[] {
	if (option?.isCloud === true) {
		return [...codexReasoningEfforts];
	}

	const servedOutsideLlamaCpp =
		option?.provider === EXTERNAL_PROVIDER || (option?.runtimeId !== undefined && option.runtimeId !== LLAMACPP_RUNTIME_ID);
	if (servedOutsideLlamaCpp && option?.isReasoningModel !== true) {
		return [];
	}

	if (option?.isReasoningModel === true && option.isReasoningEffortCapable !== false) {
		return [...reasoningEfforts];
	}

	return [...binaryReasoningEfforts];
}
