import { Alert, Box, Grid, Group, Loader, Stack, Text, Title } from "@mantine/core";
import { IconSettings } from "@tabler/icons-react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { TFunction } from "i18next";
import { type ReactNode, useMemo, useRef, useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type {
	XeLocalAiEngineClientEndpointsNodeSettingsV1NodeSettingsResponse as NodeSettingsResponse,
	XeLocalAiEngineClientEndpointsNodeSettingsV1SaveNodeSettingsRequest as SaveNodeSettingsRequest,
	SaveNodeSettingsResponse,
} from "@/core/api/generated";
import {
	getDevelopmentCapabilityOptions,
	getNodeSettingsOptions,
	getNodeSettingsQueryKey,
	saveNodeSettingsMutation,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { useDeveloperModeStore } from "@/core/dev-tools/stores/DeveloperModeStore";
import { isCompactViewport } from "@/core/layout/constants/LayoutBreakpoints";
import { useUiMode } from "@/core/layout/hooks/useUiMode";
import useWindowDimensions from "@/core/layout/hooks/useWindowDimensions";
import { DownloadProgressPanel } from "@/core/model-downloads/components/DownloadProgressPanel/DownloadProgressPanel";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { PageHeader } from "@/core/ui/components/PageHeader/PageHeader";
import { PageShell } from "@/core/ui/components/PageShell/PageShell";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { useUnsavedChangesGuard } from "@/core/ui/hooks/useUnsavedChangesGuard";
import { toast } from "@/core/ui/notifications/Toast";
import { ImageRuntimeSourceBuildCard } from "@/features/node-settings/components/ImageRuntimeSourceBuildCard";
import { LlamaCppUpdaterPanel } from "@/features/node-settings/components/LlamaCppUpdaterPanel";
import { ManagedPythonCard } from "@/features/node-settings/components/ManagedPythonCard";
import { NodeChangePasswordCard } from "@/features/node-settings/components/NodeChangePasswordCard";
import { NodeSessionsCard } from "@/features/node-settings/components/NodeSessionsCard";
import {
	NodeSettingsBrowserPreferencesCard,
	NodeSettingsIntegrationPanels,
} from "@/features/node-settings/components/NodeSettingsAuxiliaryPanels";
import { NodeSettingsBrowserOnlyBadge } from "@/features/node-settings/components/NodeSettingsBrowserOnlyBadge";
import { NodeSettingsChatTimeoutCard } from "@/features/node-settings/components/NodeSettingsChatTimeoutCard";
import { nodeSettingsFieldLabelText } from "@/features/node-settings/components/NodeSettingsFieldPresentation";
import { NodeSettingsFieldsCard } from "@/features/node-settings/components/NodeSettingsFieldsCard";
import { NodeSettingsHfTokenCard } from "@/features/node-settings/components/NodeSettingsHfTokenCard";
import { confirmRiskySave } from "@/features/node-settings/components/NodeSettingsRiskySaveConfirm";
import { NodeSettingsSandboxProfileCard } from "@/features/node-settings/components/NodeSettingsSandboxProfileCard";
import { NodeSettingsSaveBar } from "@/features/node-settings/components/NodeSettingsSaveBar";
import { NodeSettingsSearch } from "@/features/node-settings/components/NodeSettingsSearch";
import { NodeSettingsSectionNav } from "@/features/node-settings/components/NodeSettingsSectionNav";
import { RuntimeCards } from "@/features/node-settings/components/RuntimeCard";
import { SourceBuildCard } from "@/features/node-settings/components/SourceBuildCard";
import { WhisperRuntimeSourceBuildCard } from "@/features/node-settings/components/WhisperRuntimeSourceBuildCard";
import { useNodeSettingsModelOptions } from "@/features/node-settings/hooks/useNodeSettingsModelOptions";
import { useRecommendedModelDownloads } from "@/features/node-settings/hooks/useRecommendedModelDownloads";
import { toNodeSettingsFieldBounds } from "@/features/node-settings/models/NodeSettingsFieldBounds";
import {
	applyExternalAccessPreset,
	type ExternalAccessPreset,
	isExternalAccessBooleanField,
	type NodeSettingsFieldsForm,
	toNodeSettingsFieldsForm,
} from "@/features/node-settings/models/NodeSettingsFieldsModel";
import {
	type NodeSettingsTimeoutInput,
	nodeSettingsDefaults,
	toValidNodeSettingsTimeoutSeconds,
} from "@/features/node-settings/models/NodeSettingsModel";
import {
	buildNodeSettingsRequest,
	summarizePendingChanges,
	touchesRestartGatedField,
} from "@/features/node-settings/models/NodeSettingsSaveRequest";
import {
	defaultNodeSettingsSection,
	isAdvancedNodeSettingsSection,
	type NodeSettingsSectionId,
	nodeSettingsSectionIds,
	nodeSettingsSectionLabel,
	nodeSettingsSectionOf,
} from "@/features/node-settings/models/NodeSettingsSections";
import { RestartRequiredFieldsContext } from "@/features/node-settings/models/RestartRequiredFieldsContext";
import { invalidateAfterNodeSettingsSave } from "@/features/node-settings/queries/NodeSettingsInvalidation";
import { useEffectiveToolCapableModels } from "@/features/node-settings/queries/useEffectiveToolCapableModels";
import { VoiceSettingsCard } from "@/features/voice/components/VoiceSettingsCard";

// One id for every save outcome (validation error, save error, saved), so a corrected save replaces the earlier error
// toast instead of stacking beside it.
const SAVE_TOAST_ID = "node-settings-save";

// The form's label for a flagged model setting. Three of them are labeled under keys of their own card.
function staleModelFieldLabel(t: TFunction, field: string): string {
	switch (field) {
		case "keepModelWarmModelName":
			return t("pages.nodeSettings.fields.keepModelWarm.modelLabel", "Model to keep warm");
		case "autoEffortFastModelName":
			return t("pages.nodeSettings.fields.autoEffortFastModel.label", "Fast model for automatic reasoning effort");
		case "knowledgeEmbeddingModelName":
			return t("pages.nodeSettings.fields.embeddingModel.label", "Embedding model");
		default:
			return nodeSettingsFieldLabelText(t, field);
	}
}

interface NodeSettingsProps {
	// The active section, from the route's `?section=` search param. Absent means the page keeps its own selection,
	// starting at General.
	readonly section?: NodeSettingsSectionId;
	readonly onSectionChange?: (section: NodeSettingsSectionId) => void;
	// The application update-channel picker. It lives in another feature, so the route supplies it.
	readonly updateChannelSelector?: ReactNode;
	// The per-role isolation table. It belongs to the development feature, so the route supplies it.
	readonly sandboxIsolationPanel?: ReactNode;
}

export function NodeSettings({ section, onSectionChange, updateChannelSelector, sandboxIsolationPanel }: NodeSettingsProps) {
	const { t } = useTranslation();
	const queryClient = useQueryClient();
	const { confirm } = useConfirm();
	const nodeSettingsErrorMessage = (error: unknown): string =>
		apiErrorMessage(error, t("pages.nodeSettings.unexpectedError", "Unexpected node settings error"));
	const {
		data: settings,
		isLoading: settingsIsLoading,
		error: settingsError,
		refetch: settingsRefetch,
		isFetching: settingsIsFetching,
	} = useQuery(getNodeSettingsOptions());
	const developerMode = useDeveloperModeStore((state) => state.developerMode);
	const { toggle: toggleDeveloperMode } = useDeveloperModeStore((state) => state.actions);
	const savedUiMode = useUiMode();
	// Phone width, or a viewport too short for a sticky section list beside the content (phone landscape).
	const { width, height } = useWindowDimensions();
	const compactNav = isCompactViewport(width, height);
	const [timeoutSeconds, setTimeoutSeconds] = useState<NodeSettingsTimeoutInput>(
		nodeSettingsDefaults.maxMessageRequestTimeoutSeconds,
	);

	const [ownSection, setOwnSection] = useState<NodeSettingsSectionId>(defaultNodeSettingsSection);
	const activeSection = section ?? ownSection;
	const selectSection = onSectionChange ?? setOwnSection;
	const [showAdvancedSections, setShowAdvancedSections] = useState(false);
	const [searching, setSearching] = useState(false);
	// Bumped to clear the search box (it owns its query) when the operator picks a section while searching.
	const [searchResetKey, setSearchResetKey] = useState(0);
	const searchResultsRef = useRef<HTMLDivElement>(null);
	const handleSelectSection = (next: NodeSettingsSectionId): void => {
		if (searching) {
			setSearching(false);
			setSearchResetKey((key) => key + 1);
		}
		selectSection(next);
	};

	// The whole page is ONE draft. `fieldsForm` is the editable draft; `fieldsBaseline` is the last-loaded authoritative
	// state — only fields that differ from the baseline are sent on save (optional-request semantics).
	const [fieldsForm, setFieldsForm] = useState<NodeSettingsFieldsForm>(() => toNodeSettingsFieldsForm(undefined));
	const [fieldsBaseline, setFieldsBaseline] = useState<NodeSettingsFieldsForm>(() => toNodeSettingsFieldsForm(undefined));
	// The server state the draft was last seeded from, and whether the operator has since touched anything. Together
	// they decide whether a newly arrived `settings` may be adopted.
	const [seededSource, setSeededSource] = useState<NodeSettingsResponse | SaveNodeSettingsResponse>();
	const [isDirty, setIsDirty] = useState(false);
	// Sections are a `?section=` search param on the same route, so switching one is not leaving the page.
	useUnsavedChangesGuard({ isDirty, allowSameRoute: true });
	// The profile the operator just picked and has not since overridden by hand. UI-only, deliberately NOT a form field:
	// keeping it out of the draft is what makes "a save carries the profile OR the switches, never both" expressible.
	const [pendingPreset, setPendingPreset] = useState<ExternalAccessPreset | null>(null);
	const [fieldErrors, setFieldErrors] = useState<Readonly<Record<string, string>>>({});
	const fieldBounds = useMemo(() => toNodeSettingsFieldBounds(settings), [settings]);

	const modelOptions = useNodeSettingsModelOptions(fieldsForm, fieldErrors);

	const recommendedDownloads = useRecommendedModelDownloads();

	const effectiveToolCapableModels = useEffectiveToolCapableModels();
	// The workloads the high profile would refuse on this host. Read only while the Sandbox section is open; it shares the
	// development capability cache entry, which a saved profile change invalidates below.
	const capabilityQuery = useQuery({
		...getDevelopmentCapabilityOptions(),
		enabled: activeSection === "sandbox",
	});

	// Replaces the draft (and the save baseline) with a server state. Every deliberate "take the server's values" path
	// goes through here: the first load, Reset, and a successful save.
	const seedDraft = (loaded: NodeSettingsResponse | SaveNodeSettingsResponse): void => {
		const form = toNodeSettingsFieldsForm(loaded);
		setFieldsForm(form);
		setFieldsBaseline(form);
		setSeededSource(loaded);
		setIsDirty(false);
		setPendingPreset(null);
		setTimeoutSeconds(loaded.maxMessageRequestTimeoutSeconds ?? nodeSettingsDefaults.maxMessageRequestTimeoutSeconds);
	};

	// Adopt every newer server state while the draft is PRISTINE. Seeding only once was wrong in both directions: the
	// page can mount against a cached response, seed from it, and then ignore the mount refetch's fresher values — a
	// Save would submit the stale ones straight back over the newer server state. Once the operator has typed, adoption
	// stops, because a background refetch (window focus, the post-save invalidation) must never discard their edits.
	// Reset re-seeds explicitly below and Save re-seeds from its own response, so both still take the server's values.
	// Adjusted during render rather than in an effect so the values are on the paint, not one paint later.
	if (settings !== undefined && settings !== seededSource && !isDirty) {
		seedDraft(settings);
	}

	const minTimeout = settings?.minMessageRequestTimeoutSeconds ?? nodeSettingsDefaults.minMessageRequestTimeoutSeconds;
	const maxTimeout =
		settings?.maxAllowedMessageRequestTimeoutSeconds ?? nodeSettingsDefaults.maxAllowedMessageRequestTimeoutSeconds;
	const timeoutToSave = useMemo(
		() => toValidNodeSettingsTimeoutSeconds(timeoutSeconds, minTimeout, maxTimeout),
		[maxTimeout, minTimeout, timeoutSeconds],
	);
	const timeoutBaseline = seededSource?.maxMessageRequestTimeoutSeconds ?? nodeSettingsDefaults.maxMessageRequestTimeoutSeconds;

	// The save body and the save bar's counts come from the same diff, so the bar never promises a change Save skips.
	// Developer-only fields are included ONLY when developer mode is on (off-mode their cards are unmounted).
	const draftRequest = useMemo(
		() =>
			buildNodeSettingsRequest(fieldsForm, fieldsBaseline, fieldBounds, developerMode, pendingPreset, effectiveToolCapableModels),
		[fieldsForm, fieldsBaseline, fieldBounds, developerMode, pendingPreset, effectiveToolCapableModels],
	);
	const restartRequiredFields = useMemo(
		() => new Set<string>(settings?.restartRequiredFields ?? []),
		[settings?.restartRequiredFields],
	);
	const pendingChanges = summarizePendingChanges(draftRequest, fieldsForm, fieldsBaseline, restartRequiredFields);
	const timeoutChanged = timeoutSeconds !== timeoutBaseline;
	const changedFields: string[] = [...pendingChanges.changed, ...(timeoutChanged ? ["maxMessageRequestTimeoutSeconds"] : [])];
	const dirtyCounts = new Map<NodeSettingsSectionId, number>();
	for (const field of changedFields) {
		const fieldSection = nodeSettingsSectionOf(field);
		if (fieldSection !== undefined) {
			dirtyCounts.set(fieldSection, (dirtyCounts.get(fieldSection) ?? 0) + 1);
		}
	}

	const handleFieldChange = <K extends keyof NodeSettingsFieldsForm>(field: K, value: NodeSettingsFieldsForm[K]): void => {
		setIsDirty(true);
		// A switch edited by hand after a preset click wins: the save then carries the booleans and the server stamps the
		// profile "custom", instead of honoring the preset and discarding the edit.
		if (isExternalAccessBooleanField(field)) {
			setPendingPreset(null);
		}
		setFieldsForm((current) => ({ ...current, [field]: value }));
		// Clear a field's stale error as soon as the operator edits it.
		setFieldErrors((current) => {
			if (current[field as string] === undefined) {
				return current;
			}
			const next = { ...current };
			delete next[field as string];
			return next;
		});
	};

	const handleApplyExternalAccessPreset = (preset: ExternalAccessPreset): void => {
		setIsDirty(true);
		setFieldsForm((current) => applyExternalAccessPreset(current, preset));
		setPendingPreset(preset);
	};

	const handleTimeoutChange = (value: NodeSettingsTimeoutInput): void => {
		setIsDirty(true);
		setTimeoutSeconds(value);
	};

	const saveMutation = useMutation({
		...saveNodeSettingsMutation(),
		onSuccess: async (updatedSettings: SaveNodeSettingsResponse, variables: { body: SaveNodeSettingsRequest }) => {
			// Restart-gated fields (the response's restartRequiredFields) persist immediately but the running node keeps its
			// old value, so the save notice has to say so instead of implying the change is already live.
			toast.success(
				touchesRestartGatedField(variables.body, new Set(updatedSettings.restartRequiredFields ?? []))
					? t(
							"pages.nodeSettings.savedRestartRequired",
							"Node settings saved. Some changes wait for a node restart; the banner at the top lists them.",
						)
					: t("pages.nodeSettings.saved", "Node settings saved."),
				{ id: SAVE_TOAST_ID },
			);
			seedDraft(updatedSettings);
			setFieldErrors({});
			// Seeding the shared query is also what re-renders the navigation rail after a uiMode change, and what the
			// voice runtime reads its gate from.
			queryClient.setQueryData(getNodeSettingsQueryKey(), updatedSettings);
			await invalidateAfterNodeSettingsSave(queryClient, variables.body);
		},
		onError: (error) => toast.error(nodeSettingsErrorMessage(error), { id: SAVE_TOAST_ID }),
	});

	// A validation failure can sit in a section the operator is not looking at; take them to the first one.
	const showErrors = (errors: Readonly<Record<string, string>>): void => {
		setFieldErrors(errors);
		toast.error(t("pages.nodeSettings.fields.validationError", "Some settings are invalid. Fix the highlighted fields."), {
			id: SAVE_TOAST_ID,
		});
		const firstSection = Object.keys(errors)
			.map(nodeSettingsSectionOf)
			.find((candidate) => candidate !== undefined);
		if (firstSection !== undefined && firstSection !== activeSection) {
			selectSection(firstSection);
		}
	};

	const handleSave = async (): Promise<void> => {
		if (timeoutToSave === undefined) {
			selectSection("chat");
			return;
		}
		if (modelOptions.keepWarmModelUnavailable) {
			showErrors({ ...fieldErrors, keepModelWarmModelName: "unavailableKeepWarmModel" });
			return;
		}
		if (Object.keys(draftRequest.errors).length > 0) {
			showErrors(draftRequest.errors);
			return;
		}
		if (!(await confirmRiskySave(draftRequest.body, confirm, t))) {
			return;
		}
		setFieldErrors({});
		saveMutation.mutate({ body: { ...draftRequest.body, maxMessageRequestTimeoutSeconds: timeoutToSave } });
	};

	// Reset is the operator asking for the server's values, so it is the one refetch that DOES replace the draft. It
	// seeds from the refetch's own result rather than clearing the seeded flag, which would re-seed from the stale
	// cached state one render before the fresh response arrives.
	const handleReset = async (): Promise<void> => {
		const reloaded = await settingsRefetch();
		if (reloaded.data !== undefined) {
			seedDraft(reloaded.data);
			setFieldErrors({});
		}
	};

	// Simple UI mode lists the everyday sections; the advanced ones sit behind a toggle but stay reachable by URL, so a
	// linked advanced section is listed even while the toggle is off.
	const isSimpleMode = savedUiMode === "simple";
	const visibleSections = nodeSettingsSectionIds.filter(
		(candidate) =>
			!isSimpleMode || showAdvancedSections || candidate === activeSection || !isAdvancedNodeSettingsSection(candidate),
	);

	// Sections are mounted on first show and then kept (hidden), so a card's unsaved input survives a search or a section
	// switch. Adjusted during render, React's pattern for state derived from changing inputs.
	const [mountedSections, setMountedSections] = useState<readonly NodeSettingsSectionId[]>([]);
	const shownSections = searching ? visibleSections : [activeSection];
	if (shownSections.some((id) => !mountedSections.includes(id))) {
		setMountedSections([...new Set([...mountedSections, ...shownSections])]);
	}

	const renderFields = (shown: NodeSettingsSectionId): ReactNode => (
		<NodeSettingsFieldsCard
			section={shown}
			form={fieldsForm}
			bounds={fieldBounds}
			errors={modelOptions.visibleErrors}
			onChange={handleFieldChange}
			onApplyPreset={handleApplyExternalAccessPreset}
			showDeveloperFields={developerMode}
			draftModelOptions={modelOptions.draftModelOptions}
			keepWarmModelOptions={modelOptions.keepWarmModelOptions}
			autoEffortFastModelOptions={modelOptions.autoEffortFastModelOptions}
			backgroundModelOptions={modelOptions.backgroundModelOptions}
			rerankerModelOptions={modelOptions.rerankerModelOptions}
			embeddingModelOptions={modelOptions.embeddingModelOptions}
			intentRouterOptions={modelOptions.intentRouterOptions}
			onDownloadRecommendedReranker={recommendedDownloads.reranker.start}
			isDownloadRecommendedRerankerPending={recommendedDownloads.reranker.isPending}
			isRecommendedRerankerInFlight={recommendedDownloads.reranker.isInFlight}
			onDownloadRecommendedEmbedding={recommendedDownloads.embedding.start}
			isDownloadRecommendedEmbeddingPending={recommendedDownloads.embedding.isPending}
			isRecommendedEmbeddingInFlight={recommendedDownloads.embedding.isInFlight}
			updateChannelSelector={updateChannelSelector}
		/>
	);

	const renderSection = (shown: NodeSettingsSectionId): ReactNode => {
		const fields = renderFields(shown);
		switch (shown) {
			case "general":
				return (
					<>
						{fields}
						<NodeSettingsBrowserPreferencesCard developerMode={developerMode} onToggleDeveloperMode={toggleDeveloperMode} />
						<NodeChangePasswordCard />
						<NodeSessionsCard />
					</>
				);
			case "chat":
				return (
					<>
						<NodeSettingsChatTimeoutCard
							value={timeoutSeconds}
							min={minTimeout}
							max={maxTimeout}
							invalid={timeoutToSave === undefined}
							onChange={handleTimeoutChange}
						/>
						{fields}
					</>
				);
			case "runtimes":
				return (
					<>
						<RuntimeCards />
						<LlamaCppUpdaterPanel />
						<SourceBuildCard />
						<ImageRuntimeSourceBuildCard />
						<WhisperRuntimeSourceBuildCard />
						<ManagedPythonCard />
						{fields}
					</>
				);
			case "models":
				return (
					<>
						{fields}
						<NodeSettingsHfTokenCard />
					</>
				);
			case "knowledge":
				return (
					<>
						{fields}
						<DownloadProgressPanel
							inFlight={recommendedDownloads.progressNames}
							downloadStatuses={recommendedDownloads.downloadStatuses}
							onCancel={recommendedDownloads.cancelDownload}
							cancellingModelName={recommendedDownloads.cancellingModelName}
						/>
					</>
				);
			case "voice":
				return (
					<>
						<VoiceSettingsCard
							voiceFeatureEnabled={fieldsForm.voiceFeatureEnabled}
							defaultVoiceProfile={fieldsForm.defaultVoiceProfile}
							onVoiceFeatureEnabledChange={(enabled) => handleFieldChange("voiceFeatureEnabled", enabled)}
							onDefaultVoiceProfileChange={(profile) => handleFieldChange("defaultVoiceProfile", profile)}
							browserOnlyBadge={<NodeSettingsBrowserOnlyBadge />}
						/>
						{fields}
					</>
				);
			case "integrations":
				return <NodeSettingsIntegrationPanels />;
			case "sandbox":
				return (
					<>
						<NodeSettingsSandboxProfileCard
							form={fieldsForm}
							errors={modelOptions.visibleErrors}
							onChange={handleFieldChange}
							effectiveProfile={seededSource?.sandboxSecurityProfile}
							highRefusals={capabilityQuery.data?.highProfileRefusals}
						/>
						{sandboxIsolationPanel}
					</>
				);
			default:
				return fields;
		}
	};

	return (
		<PageShell>
			<RestartRequiredFieldsContext.Provider value={restartRequiredFields}>
				<PageHeader
					title={t("pages.nodeSettings.title", "Node settings")}
					icon={<IconSettings size={24} />}
					subtitle={t("pages.nodeSettings.subtitle", "Tune non-secret local runtime settings stored on this worker.")}
				/>

				{settingsIsLoading ? (
					<Group gap="sm">
						<Loader size="sm" />
						<Text c="dimmed">{t("pages.nodeSettings.loading", "Loading node settings…")}</Text>
					</Group>
				) : null}

				{settingsError ? <InlineErrorAlert message={nodeSettingsErrorMessage(settingsError)} /> : null}

				{/* Stored model ids this node can no longer route (an older id format). Nothing rewrites them: the operator
				    picks each model again; the node's suggestion is only shown, never applied. */}
				{(settings?.staleModelSettings ?? []).length > 0 ? (
					<Alert
						color="orange"
						variant="light"
						title={t("pages.nodeSettings.staleModels.title", "Re-select these models")}
						data-testid="node-settings-stale-models"
					>
						<Stack gap={4}>
							{(settings?.staleModelSettings ?? []).map((stale) => (
								<Text key={stale.field} size="sm" data-testid={`node-settings-stale-model-${stale.field}`}>
									{stale.suggestion
										? t(
												"pages.nodeSettings.staleModels.rowWithSuggestion",
												"{{field}}: {{value}} can no longer be used. Re-select it, for example {{suggestion}}.",
												{ field: staleModelFieldLabel(t, stale.field), value: stale.value, suggestion: stale.suggestion },
											)
										: t("pages.nodeSettings.staleModels.row", "{{field}}: {{value}} can no longer be used. Re-select it.", {
												field: staleModelFieldLabel(t, stale.field),
												value: stale.value,
											})}
								</Text>
							))}
						</Stack>
					</Alert>
				) : null}

				<Grid gap="lg">
					{/* xl, not md, for the narrow column: from lg the desktop sidebar takes 220px, so md's quarter left the
					    labels ~100px. The sticky list caps at the viewport minus the app header, the page header above it
					    (before the page scrolls) and the save bar, and scrolls itself, so on a short window (1280×720) its
					    last sections are not stranded under the save bar. */}
					<Grid.Col span={compactNav ? 12 : { base: 12, sm: 4, xl: 3 }}>
						<Box
							pos={compactNav ? "static" : "sticky"}
							top={0}
							mah={compactNav ? undefined : "calc(100dvh - 17rem)"}
							style={compactNav ? undefined : { overflowY: "auto" }}
						>
							<NodeSettingsSearch
								key={searchResetKey}
								resultsRef={searchResultsRef}
								onSearchingChange={setSearching}
								onShowAdvanced={isSimpleMode && !showAdvancedSections ? () => setShowAdvancedSections(true) : undefined}
							/>
							<NodeSettingsSectionNav
								compact={compactNav}
								sections={visibleSections}
								active={activeSection}
								onSelect={handleSelectSection}
								dirtyCounts={dirtyCounts}
								advancedToggle={
									isSimpleMode
										? { shown: showAdvancedSections, onToggle: () => setShowAdvancedSections((shown) => !shown) }
										: undefined
								}
							/>
						</Box>
					</Grid.Col>
					<Grid.Col span={compactNav ? 12 : { base: 12, sm: 8, xl: 9 }}>
						{/* One tree for both views: a section stays mounted once shown and is only hidden, so starting or ending a
						    search never remounts a card and loses its unsaved input. A search shows every listed section, so the
						    box can filter what is rendered; Simple mode keeps the advanced ones out until they are shown. */}
						<Stack gap="xl" ref={searchResultsRef} data-testid={searching ? "node-settings-search-results" : undefined}>
							{nodeSettingsSectionIds
								.filter((id) => mountedSections.includes(id))
								.map((shown) => {
									const searched = searching && visibleSections.includes(shown);
									const label = nodeSettingsSectionLabel(t, shown);
									return (
										<Box
											key={shown}
											display={searched || (!searching && shown === activeSection) ? undefined : "none"}
											data-testid={!searching && shown === activeSection ? `node-settings-section-content-${shown}` : undefined}
										>
											<Stack gap="sm" data-search-section={searched ? label : undefined}>
												{searched ? (
													<Title order={2} size="h3">
														{label}
													</Title>
												) : null}
												<Stack gap="lg" data-search-cards={searched ? true : undefined}>
													{renderSection(shown)}
												</Stack>
											</Stack>
										</Box>
									);
								})}
						</Stack>
					</Grid.Col>
				</Grid>

				<NodeSettingsSaveBar
					compact={compactNav}
					unsavedCount={changedFields.length}
					restartCount={pendingChanges.restartRequired.length}
					canSave={changedFields.length > 0 && !saveMutation.isPending}
					canReset={isDirty && !settingsIsFetching}
					isSaving={saveMutation.isPending}
					onSave={handleSave}
					onReset={handleReset}
				/>
			</RestartRequiredFieldsContext.Provider>
		</PageShell>
	);
}
