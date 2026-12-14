import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useEffect, useMemo } from "react";
import { useTranslation } from "react-i18next";

import { getLocalModelDetailsOptions, listLocalModelsOptions } from "@/core/api/generated/@tanstack/react-query.gen";
import {
	hasNoLocalChatModels,
	resolveLocalDefaultModelCapabilities,
	resolveLocalDefaultModelName,
	toChatModelOptions,
} from "@/core/models/ChatModelOptions";
import { EXTERNAL_MODEL_ID_PREFIX } from "@/core/models/LocalModelProviders";
import type { ModelOption } from "@/core/models/ModelOption";
import { localDefaultModelValue, toNodeChatRequestModel } from "@/core/models/NodeChatModelSelection";
import type { ReasoningEffort } from "@/features/chat/models/ChatModels";
import { deriveModelDisplay, deriveModelIdDisplay } from "@/features/chat/models/ModelDisplay";
import { resolveContextCapacityTokens, shouldFetchLocalModelDetails } from "@/features/chat/pages/ChatModelDetailsQuery";
import { resolveAvailableReasoningEfforts } from "@/features/chat/pages/ChatReasoningEfforts";
import { useCodexModelOptions } from "@/features/chat/queries/useCodexModelOptions";
import { useExternalModelOptions } from "@/features/chat/queries/useExternalModelOptions";
import { clampReasoningEffort, useNodeChatPreferencesStore } from "@/features/chat/stores/NodeChatPreferencesStore";

// Base identity for the synthetic "Local default" composer option. Capabilities are filled in dynamically inside
// modelOptions (see below) from the concrete model the runtime will resolve, so picking "Local default" mirrors the
// reasoning/tool controls of picking that model directly. The false capabilities here are only the pre-load default
// (used until the local model list arrives).
const localDefaultModelOptionBase: ModelOption = {
	value: localDefaultModelValue,
	label: "Local default",
	displayName: "Local runtime default",
	isReasoningModel: false,
	isNativeReasoningModel: false,
	isToolCapable: false,
	isMultimodal: false,
	statusLabel: "Runtime-selected model",
};

interface ChatModelSelectionInput {
	// Set in owner-embedded mode: the displayed model comes from the pinned agent, not the operator's store.
	pinnedAgentId?: string;
	pinnedAgentModelProfile?: string | null;
	scopedModelPending: boolean;
}

interface ChatModelSelection {
	modelOptions: ModelOption[];
	cloudModelOptions: ModelOption[];
	selectedModel: string;
	reasoningEffort: ReasoningEffort;
	availableReasoningEfforts: ReasoningEffort[];
	activeModelToolCapable: boolean;
	activeModelMultimodal: boolean;
	showNoModelGuidance: boolean;
	effectiveMaxContextTokens?: number;
	contextModelLabel: string;
	setSelectedModel: (model: string) => void;
	setReasoningEffort: (effort: ReasoningEffort) => void;
}

/** The composer's model list, the active selection and everything derived from it (capabilities, context meter). */
export function useChatModelSelection({
	pinnedAgentId,
	pinnedAgentModelProfile,
	scopedModelPending,
}: ChatModelSelectionInput): ChatModelSelection {
	const { t } = useTranslation();
	// The sentinel's copy is user-facing, so it is translated here; the base keeps only the identity and capabilities.
	const localDefaultOption = useMemo<ModelOption>(
		() => ({
			...localDefaultModelOptionBase,
			label: t("pages.chat.localDefaultModel.label", "Local default"),
			displayName: t("pages.chat.localDefaultModel.displayName", "Local runtime default"),
			statusLabel: t("pages.chat.localDefaultModel.statusLabel", "Runtime-selected model"),
		}),
		[t],
	);
	const preferredModel = useNodeChatPreferencesStore((state) => state.selectedModel);
	const preferredReasoningEffort = useNodeChatPreferencesStore((state) => state.reasoningEffort);
	const { setSelectedModel, setReasoningEffort } = useNodeChatPreferencesStore((state) => state.actions);
	const selectedModel = pinnedAgentId ? (pinnedAgentModelProfile ?? localDefaultModelValue) : preferredModel;

	const { data: localModelsData } = useQuery({
		...listLocalModelsOptions(),
		// Keep the prior model list while a refetch is in flight so the picker does not flash the selection as
		// unavailable while the list reloads.
		placeholderData: keepPreviousData,
	});

	const listedModelOptions = useMemo<ModelOption[]>(() => {
		const response = localModelsData;
		if (!response) {
			return [localDefaultOption];
		}

		// Mirror the resolved concrete model's capabilities onto the Local-default option so its reasoning/tool
		// controls match picking that model directly (see resolveLocalDefaultModelCapabilities).
		const items = response.items ?? [];
		const localDefaultModelOption: ModelOption = {
			...localDefaultOption,
			...resolveLocalDefaultModelCapabilities(items),
		};
		return [localDefaultModelOption, ...toChatModelOptions(items)];
	}, [localModelsData, localDefaultOption]);
	// Cloud (Codex + Azure) model options — empty array when signed out; non-empty only when Codex session active.
	const codexModelOptions = useCodexModelOptions();
	// Models served by an operator-registered external OpenAI-compatible endpoint, one per registered model.
	const externalModelOptions = useExternalModelOptions();
	// Everything the node can send to that its own installed-model list will never contain. The picker and the
	// selection lookup treat cloud and external entries the same way, so they share one list; only the picker's
	// grouping tells them apart (external options carry their connection identity).
	const cloudModelOptions = useMemo(
		() => [...codexModelOptions, ...externalModelOptions],
		[codexModelOptions, externalModelOptions],
	);
	// A concrete pick the loaded lists do not contain (its runtime failed to list, or the model is gone) is shown as
	// itself with a marker, never replaced by the default: what the picker shows is what a send names, the node serves
	// or refuses exactly that model, and only an explicit pick writes the store. Before the list loads nothing is known.
	const selectionUnlisted =
		localModelsData !== undefined &&
		toNodeChatRequestModel(selectedModel) !== undefined &&
		!listedModelOptions.some((option) => option.value === selectedModel) &&
		!cloudModelOptions.some((option) => option.value === selectedModel);
	const modelOptions = useMemo<ModelOption[]>(
		() =>
			selectionUnlisted
				? [
						...listedModelOptions,
						{
							value: selectedModel,
							label: selectedModel,
							statusLabel: t("pages.chat.modelSelector.unavailableInList", "Unavailable in the current list"),
						},
					]
				: listedModelOptions,
		[listedModelOptions, selectedModel, selectionUnlisted, t],
	);
	// Pre-empt the first-send ModelNotInstalled failure with inline guidance, instead of only surfacing it
	// after a failed send (ChatMessage's error Alert). Gated on BOTH no installed local chat model AND no signed-in
	// cloud provider — a Codex/Azure session is still a usable send path, so the guidance would be misleading there.
	// `localModelsData !== undefined` guards the pre-load default-only modelOptions shape (before the query
	// resolves) from being mistaken for a genuinely empty node.
	const showNoModelGuidance =
		localModelsData !== undefined && hasNoLocalChatModels(listedModelOptions) && cloudModelOptions.length === 0;
	const selectedModelOption = useMemo(
		() =>
			modelOptions.find((option) => option.value === selectedModel) ??
			cloudModelOptions.find((option) => option.value === selectedModel),
		[cloudModelOptions, modelOptions, selectedModel],
	);
	// Per-model capability gating: the tool controls gate on the model's `tools` capability (combined with the
	// node-wide gate inside ChatInputArea), image attachment on its vision projector.
	const activeModelToolCapable = selectedModelOption?.isToolCapable ?? false;
	const activeModelMultimodal = selectedModelOption?.isMultimodal ?? false;
	// Which effort vocabulary this model's provider actually honors — see ChatReasoningEfforts for the rule.
	const availableReasoningEfforts = useMemo<ReasoningEffort[]>(() => {
		// While the catalog loads, a binary fallback would overwrite a saved graded preference.
		if (selectedModel.startsWith(EXTERNAL_MODEL_ID_PREFIX) && !selectedModelOption?.provider) {
			return [];
		}
		return resolveAvailableReasoningEfforts(selectedModelOption);
	}, [selectedModel, selectedModelOption]);

	// Keep the selected reasoning effort valid for the active model's reasoning mode so the composer never SENDS an
	// effort the model can't honor. Graded models accept none/low/medium/high; binary models accept on/none; Codex
	// models add minimal/xhigh. When the current effort isn't in the active model's set (a Codex "xhigh" carried onto
	// a graded model, or a binary "on" carried onto a graded model) clampReasoningEffort maps to the nearest valid
	// level that PRESERVES reasoning intent — xhigh→high, minimal→low, graded→"on" for binary — instead of collapsing
	// reasoning OFF. Only "none" maps to "none". Runs on every model switch and on first load.
	//
	// A model with no effort vocabulary (an external model that declares no reasoning) sends "none" and leaves the stored
	// preference alone, so switching back to a reasoning model does not find reasoning silently turned off.
	const reasoningEffort: ReasoningEffort = availableReasoningEfforts.length === 0 ? "none" : preferredReasoningEffort;
	useEffect(() => {
		if (availableReasoningEfforts.length === 0) {
			return;
		}
		const clamped = clampReasoningEffort(preferredReasoningEffort, availableReasoningEfforts);
		if (clamped !== preferredReasoningEffort) {
			setReasoningEffort(clamped);
		}
	}, [availableReasoningEfforts, preferredReasoningEffort, setReasoningEffort]);
	const selectedConcreteModelName = useMemo(() => {
		const requestModel = toNodeChatRequestModel(selectedModel);
		// For the "Local default" sentinel, prefer the INSTALLED model the backend resolver will actually run
		// (resolveLocalDefaultModel mirror) over the store's selected/configured name — those may name a model whose
		// GGUF was never downloaded (configured-but-not-installed starter model), which permanently disabled the
		// model-details poll and left the context-usage meter capacity unknown ("N of —") even while an installed
		// model was serving chat fine. The store names stay as fallback for the no-installed-models case, where the
		// installed-list gate below keeps the details poll off anyway.
		// A node default that is not a node-run `rt:` id (a stale bare id, a cloud or external name) is never served by an
		// installed model, so no installed model stands in for it: it names itself, which the installed-list gate keeps
		// from being fetched instead of showing another model's details.
		const nodeDefault = localModelsData?.selectedModelName?.trim() ?? "";
		const servedByInstalledModel = nodeDefault.length === 0 || nodeDefault.toLowerCase().startsWith("rt:");
		return (
			requestModel ??
			(servedByInstalledModel ? resolveLocalDefaultModelName(localModelsData?.items ?? []) : undefined) ??
			localModelsData?.selectedModelName ??
			localModelsData?.configuredDefaultModelName ??
			""
		);
	}, [localModelsData, selectedModel]);

	// Only poll model-details when the selection can actually return them: a non-empty name whose list option, if
	// known, is available AND that is either remote (external or cloud, answered from declarations) or installed. An
	// unavailable model just retries a guaranteed failure, and a configured-but-not-installed default (its GGUF never
	// downloaded) 404s forever until the install lands. See ChatModelDetailsQuery for the full rule.
	const concreteModelInstalled = useMemo(
		() => selectedConcreteModelName.length > 0 && listedModelOptions.some((option) => option.value === selectedConcreteModelName),
		[listedModelOptions, selectedConcreteModelName],
	);
	const selectedModelDetailsEnabled =
		// Don't poll for a name we are about to replace once the pinned agent lands.
		!scopedModelPending && shouldFetchLocalModelDetails(selectedConcreteModelName, selectedModelOption, concreteModelInstalled);
	const { data: selectedModelDetails } = useQuery({
		...getLocalModelDetailsOptions({ path: { modelName: selectedConcreteModelName } }),
		enabled: selectedModelDetailsEnabled,
	});

	// Prefer the RUNNING process's effective context window (the launched -c) over the model's advertised
	// train ceiling, so the meter shows the real capacity once the model is warm; fall back to the ceiling, then unknown.
	const effectiveMaxContextTokens = resolveContextCapacityTokens(selectedModelDetails);
	// The meter names the model the way the picker's trigger does — the same shortening, so the two controls sitting a
	// few pixels apart cannot spell the same selection differently. The "Local default" sentinel keeps naming the
	// CONCRETE model the resolver picked, which has no option of its own and so goes through the raw-id shortener.
	const contextModelLabel = useMemo(() => {
		if (selectedModelOption !== undefined && selectedModelOption.value !== localDefaultModelValue) {
			return deriveModelDisplay(selectedModelOption, selectedConcreteModelName).primary;
		}

		return selectedConcreteModelName.length > 0
			? deriveModelIdDisplay(selectedConcreteModelName).primary
			: t("pages.chat.localDefaultModel.displayName", "Local runtime default");
	}, [selectedConcreteModelName, selectedModelOption, t]);

	return {
		modelOptions,
		cloudModelOptions,
		selectedModel,
		reasoningEffort,
		availableReasoningEfforts,
		activeModelToolCapable,
		activeModelMultimodal,
		showNoModelGuidance,
		effectiveMaxContextTokens,
		contextModelLabel,
		setSelectedModel,
		setReasoningEffort,
	};
}
