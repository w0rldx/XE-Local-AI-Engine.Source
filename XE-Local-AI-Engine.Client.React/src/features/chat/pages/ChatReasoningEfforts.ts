import { EXTERNAL_PROVIDER, LLAMACPP_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import type { ModelOption } from "@/core/models/ModelOption";
import type { ReasoningEffort } from "@/features/chat/models/ChatModels";
import { binaryReasoningEfforts, codexReasoningEfforts, reasoningEfforts } from "@/features/chat/stores/NodeChatPreferencesStore";

// Native reasoning and unclassified llama.cpp templates can reason by default. Keep their binary control.
// For external endpoints, reasoning alone promises neither a switch nor graded effort.
export function resolveAvailableReasoningEfforts(option: ModelOption | undefined): ReasoningEffort[] {
	if (option?.isCloud === true) {
		return [...codexReasoningEfforts];
	}

	if (option?.provider === EXTERNAL_PROVIDER) {
		if (!option.isReasoningModel) {
			return [];
		}
		if (option.isReasoningEffortCapable) {
			return [...reasoningEfforts];
		}
		return option.isThinkingSwitchCapable ? [...binaryReasoningEfforts] : [];
	}

	if (option?.runtimeId !== undefined && option.runtimeId !== LLAMACPP_RUNTIME_ID && !option.isReasoningModel) {
		return [];
	}

	return option?.isReasoningModel && option.isReasoningEffortCapable !== false
		? [...reasoningEfforts]
		: [...binaryReasoningEfforts];
}
