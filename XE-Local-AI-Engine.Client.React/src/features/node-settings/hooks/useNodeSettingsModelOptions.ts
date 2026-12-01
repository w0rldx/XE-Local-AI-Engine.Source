import { useQuery } from "@tanstack/react-query";
import { useMemo } from "react";
import { useTranslation } from "react-i18next";

import {
	getNodeSettingsOptions,
	listGraphWorkflowDefinitionsOptions,
	listLocalModelsOptions,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { toChatModelOptions, toDraftModelOptions } from "@/core/models/ChatModelOptions";
import { LLAMACPP_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { runtimeIdOf, withoutRuntimeScheme } from "@/core/models/RuntimeModelName";
import type { NodeSettingsFieldsForm } from "@/features/node-settings/models/NodeSettingsFieldsModel";

/**
 * The installed-model pickers on the settings form, the intent-router workflow picker, plus the keep-warm "model is
 * gone" visible-error overlay.
 */
export function useNodeSettingsModelOptions(form: NodeSettingsFieldsForm, errors: Readonly<Record<string, string>>) {
	const { t } = useTranslation();
	const { data: localModels } = useQuery(listLocalModelsOptions());
	// A node with graph workflows off answers an error here; the picker then offers "none" and any stored id only.
	const { data: graphDefinitions } = useQuery(listGraphWorkflowDefinitionsOptions());
	// The page's own settings query: its stale-model list says which stored values the node can no longer route.
	const { data: settings } = useQuery(getNodeSettingsOptions());
	// The draft and reranker settings hold a llama.cpp artifact key, so their options carry the key as the value.
	const draftModelOptions = useMemo(
		() =>
			toDraftModelOptions(localModels?.items ?? []).map((option) => ({
				value: option.value,
				label: option.artifactKey ?? option.value,
			})),
		[localModels],
	);
	// Keep-warm, the fast model and the learning models run on llama.cpp only, so they offer its chat models alone.
	const installedKeepWarmModelOptions = useMemo(
		() =>
			toChatModelOptions((localModels?.items ?? []).filter((model) => model.runtimeId === LLAMACPP_RUNTIME_ID)).map((option) => ({
				value: option.value,
				// The value is the routing id; no picker shows its `rt:` scheme.
				label: option.artifactKey ?? withoutRuntimeScheme(option.value),
			})),
		[localModels],
	);
	const selectedKeepWarmModel = form.keepModelWarmModelName.trim();
	// A stored value the node flags stale (a bare llama.cpp key, say): the page's re-select notice names it with its suggestion,
	// and the server saves it unchanged, so the field adds no marker of its own and never blocks the save.
	const keepWarmModelStale =
		selectedKeepWarmModel.length > 0 &&
		(settings?.staleModelSettings ?? []).some(
			(stale) => stale.field === "keepModelWarmModelName" && stale.value.trim() === selectedKeepWarmModel,
		);
	// Anything else but a llama.cpp routing id (another runtime's, an external id, a bare cloud deployment or Codex model): the
	// server keeps it as a no-op and refuses choosing it, so the field marks a stored one and it never blocks saving the other fields.
	const keepWarmModelNotLlamaCpp =
		!keepWarmModelStale && selectedKeepWarmModel.length > 0 && runtimeIdOf(selectedKeepWarmModel) !== LLAMACPP_RUNTIME_ID;
	const keepWarmModelUnavailable =
		localModels !== undefined &&
		form.keepModelWarmEnabled &&
		selectedKeepWarmModel.length > 0 &&
		!keepWarmModelStale &&
		!keepWarmModelNotLlamaCpp &&
		!installedKeepWarmModelOptions.some((option) => option.value === selectedKeepWarmModel);
	const keepWarmModelOptions = useMemo(() => {
		if (keepWarmModelStale || keepWarmModelNotLlamaCpp) {
			return [
				...installedKeepWarmModelOptions,
				{ value: selectedKeepWarmModel, label: withoutRuntimeScheme(selectedKeepWarmModel) },
			];
		}
		return keepWarmModelUnavailable
			? [
					...installedKeepWarmModelOptions,
					{
						value: selectedKeepWarmModel,
						label: t("pages.nodeSettings.fields.keepModelWarm.unavailableOption", "{{model}} (not installed)", {
							model: withoutRuntimeScheme(selectedKeepWarmModel),
						}),
					},
				]
			: installedKeepWarmModelOptions;
	}, [
		installedKeepWarmModelOptions,
		keepWarmModelStale,
		keepWarmModelNotLlamaCpp,
		keepWarmModelUnavailable,
		selectedKeepWarmModel,
		t,
	]);
	const rerankerModelOptions = useMemo(
		() =>
			(localModels?.items ?? [])
				.filter((model) => model.runtimeId === LLAMACPP_RUNTIME_ID)
				.map((model) => ({ value: model.artifactKey ?? "", label: model.artifactKey ?? "" }))
				.filter((option) => option.value.length > 0),
		[localModels],
	);

	// The embedding pin takes only installed embedding models; the backend refuses anything else at save.
	const embeddingModelOptions = useMemo(
		() =>
			(localModels?.items ?? [])
				.filter((model) => model.kind === "Embedding")
				.map((model) => ({
					value: model.modelName ?? "",
					label: model.artifactKey ?? withoutRuntimeScheme(model.modelName ?? ""),
				}))
				.filter((option) => option.value.length > 0),
		[localModels],
	);

	const selectedRouterId = form.intentRouterDefinitionId;
	const intentRouterOptions = useMemo(() => {
		const options = (graphDefinitions?.definitions ?? [])
			.map((definition) => ({ value: definition.id, label: definition.name }))
			.sort((left, right) => left.label.localeCompare(right.label));
		// A stored router whose definition is gone (or not yet loaded) stays selectable under its id, never silently blank.
		return selectedRouterId.length > 0 && !options.some((option) => option.value === selectedRouterId)
			? [...options, { value: selectedRouterId, label: selectedRouterId }]
			: options;
	}, [graphDefinitions, selectedRouterId]);

	return {
		draftModelOptions,
		intentRouterOptions,
		keepWarmModelOptions,
		// The fast model for automatic reasoning effort takes exactly the keep-warm filter: an installed llama.cpp chat
		// model, never a cloud or external id. The backend refuses anything else at save.
		autoEffortFastModelOptions: installedKeepWarmModelOptions,
		rerankerModelOptions,
		embeddingModelOptions,
		backgroundModelOptions: installedKeepWarmModelOptions,
		keepWarmModelUnavailable,
		visibleErrors: keepWarmModelUnavailable
			? { ...errors, keepModelWarmModelName: "unavailableKeepWarmModel" }
			: keepWarmModelNotLlamaCpp && errors["keepModelWarmModelName"] === undefined
				? { ...errors, keepModelWarmModelName: "keepWarmLlamaCppOnly" }
				: errors,
	};
}
