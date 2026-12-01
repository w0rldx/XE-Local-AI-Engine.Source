import { useQuery } from "@tanstack/react-query";
import { useMemo } from "react";
import { useTranslation } from "react-i18next";

import type { XeLocalAiEngineClientEndpointsRuntimesV1DirectInferenceCapabilitiesResponse as DirectInferenceCapabilities } from "@/core/api/generated";
import { listLocalModelsOptions, listRuntimeModelsOptions } from "@/core/api/generated/@tanstack/react-query.gen";
import { toChatModelOptions, toExternalModelOptions } from "@/core/models/ChatModelOptions";
import { LLAMACPP_RUNTIME_ID } from "@/core/models/LocalModelProviders";

// The providers the unified models list tags cloud entries with (the chat picker reads the same two).
const cloudProviders = new Set(["CodexOAuth", "AzureFoundry"]);

interface ModelGroup {
	group: string;
	items: { value: string; label: string }[];
}

export function useDirectInferenceModels(): {
	modelGroups: ModelGroup[];
	/** The routing ids of the llama.cpp chat models. */
	llamaCppModels: Set<string>;
	/** The routing id of each llama.cpp chat model by its artifact key, for a surface that stores the key (Model Lab). */
	llamaCppRoutingIds: Map<string, string>;
	/** The node-run models that think by default, so turning thinking off means something. */
	reasoningModels: Set<string>;
	status: "pending" | "error" | "success";
} {
	const { t } = useTranslation();
	const { data, status } = useQuery({ ...listLocalModelsOptions(), staleTime: 30_000 });
	return useMemo(() => {
		const items = data?.items ?? [];
		// Availability is not filtered here: the server refuses a model it cannot run with a classified error event.
		// A node-run model is labelled by its artifact key: the `rt:` routing id is only what the request carries.
		const toItems = (options: { value: string; label: string; displayName?: string; artifactKey?: string }[]) =>
			options.map((option) => ({ value: option.value, label: option.displayName ?? option.artifactKey ?? option.label }));
		const localOptions = toChatModelOptions(items);
		const groups: ModelGroup[] = [
			{
				group: t("pages.directInference.modelGroups.local", "Local"),
				items: toItems(localOptions),
			},
			{ group: t("pages.directInference.modelGroups.external", "External"), items: toItems(toExternalModelOptions(items)) },
			{
				group: t("pages.directInference.modelGroups.cloud", "Cloud"),
				items: items
					.filter((item) => cloudProviders.has(item.provider ?? "") && (item.modelName ?? "").length > 0)
					.map((item) => ({ value: item.modelName ?? "", label: item.displayLabel ?? item.modelName ?? "" })),
			},
		];
		const llamaCppOptions = localOptions.filter((option) => option.runtimeId === LLAMACPP_RUNTIME_ID);
		return {
			status,
			modelGroups: groups.filter((group) => group.items.length > 0),
			llamaCppModels: new Set(llamaCppOptions.map((option) => option.value)),
			llamaCppRoutingIds: new Map(llamaCppOptions.map((option) => [option.artifactKey ?? option.value, option.value])),
			reasoningModels: new Set(localOptions.filter((option) => option.isReasoningModel).map((option) => option.value)),
		};
	}, [data, status, t]);
}

/** What direct inference can do with each downloaded node-run model, by routing id; cloud and external models have none. */
export function useDirectInferenceCapabilities(): {
	capabilities: Map<string, DirectInferenceCapabilities>;
	status: "pending" | "error" | "success";
} {
	const { data, status } = useQuery({ ...listRuntimeModelsOptions(), staleTime: 30_000 });
	return useMemo(
		() => ({
			status,
			capabilities: new Map(
				(data?.models ?? []).flatMap((model) =>
					model.directInference ? [[model.routingModelId, model.directInference] as const] : [],
				),
			),
		}),
		[data, status],
	);
}
