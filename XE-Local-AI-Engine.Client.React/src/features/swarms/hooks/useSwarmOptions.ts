import { useQuery } from "@tanstack/react-query";

import { toAgentOptions } from "@/core/agents/models/AgentOption";
import { useAgentDefinitions } from "@/core/agents/queries/useAgentDefinitions";
import { listLocalModelsOptions } from "@/core/api/generated/@tanstack/react-query.gen";
import { toChatModelOptions } from "@/core/models/ChatModelOptions";
import { LLAMACPP_RUNTIME_ID, VLLM_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";

export function useSwarmOptions() {
	const definitions = useAgentDefinitions();
	const models = useQuery(listLocalModelsOptions());
	const options = toChatModelOptions(
		(models.data?.items ?? []).filter((item) => item.runtimeId === LLAMACPP_RUNTIME_ID || item.runtimeId === VLLM_RUNTIME_ID),
	);
	const saved = toAgentOptions(definitions.data ?? []);
	const agentsFor = (profile: string) =>
		saved.filter((agent) => agent.kind === "Single" && (!agent.modelProfile || agent.modelProfile === profile));
	const choices = options.map((option) => ({
		value: option.value,
		label: option.artifactKey ?? withoutRuntimeScheme(option.value),
	}));
	return { models, definitions, options, choices, agentsFor };
}
