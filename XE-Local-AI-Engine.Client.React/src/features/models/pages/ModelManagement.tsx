import { Alert, Button, Group, List, Loader, Text } from "@mantine/core";
import { IconBoxMultiple, IconFileImport, IconRefresh, IconRobot } from "@tabler/icons-react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { TFunction } from "i18next";
import { Fragment, useCallback, useMemo } from "react";
import { useTranslation } from "react-i18next";

import { nodeCapabilities } from "@/capabilities/NodeCapabilities";
import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import {
	cancelRuntimeModelDownloadMutation,
	deleteLocalModelMutation,
	deleteModelKindMutation,
	downloadRuntimeModelMutation,
	getLocalModelDetailsQueryKey,
	listLocalModelsOptions,
	listLocalModelsQueryKey,
	listRuntimeModelsQueryKey,
	putModelKindMutation,
	selectLocalModelMutation,
	verifyRuntimeModelMutation,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { useUiMode } from "@/core/layout/hooks/useUiMode";
import { DownloadProgressPanel } from "@/core/model-downloads/components/DownloadProgressPanel/DownloadProgressPanel";
import { useTestedCatalogModels } from "@/core/model-downloads/queries/useGgufDownload";
import { formatBytes } from "@/core/formatting/BytesFormatting";
import { LLAMACPP_RUNTIME_ID, STRATA_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { RuntimeVersionsButton } from "@/core/runtimes/components/RuntimeVersionsButton";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";
import { runtimeAvailability } from "@/core/runtimes/models/RuntimeAvailability";
import { useRuntimeModels, useRuntimes } from "@/core/runtimes/queries/useRuntimes";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { PageHeader } from "@/core/ui/components/PageHeader/PageHeader";
import { PageShell } from "@/core/ui/components/PageShell/PageShell";
import { SectionCard } from "@/core/ui/components/SectionCard/SectionCard";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { toast } from "@/core/ui/notifications/Toast";
import { GgufImportDialog } from "@/features/models/components/GgufImportDialog";
import { ImportProgressPanel } from "@/features/models/components/ImportProgressPanel";
import { InstalledModelsTable } from "@/features/models/components/InstalledModelsTable";
import { ModelDetailsDialog } from "@/features/models/components/ModelDetailsDialog";
import { RuntimeInspectDialog } from "@/features/models/components/RuntimeInspectDialog";
import { RuntimeModelSearch } from "@/features/models/components/RuntimeModelSearch";
import { StrataPreparationPanel } from "@/features/models/components/StrataPreparationPanel";
import { useGgufAcquisitionFlow } from "@/features/models/hooks/useGgufAcquisitionFlow";
import { useModelDetailsDialog } from "@/features/models/hooks/useModelDetailsDialog";
import { useRuntimeAcquisition } from "@/features/models/hooks/useRuntimeAcquisition";
import { toInstalledModelRows } from "@/features/models/models/LocalModelMappers";

/* eslint-disable react-doctor/no-event-handler, react-doctor/no-chain-state-updates -- Model mutations intentionally coordinate selection, dialogs, and result notifications in their user-event callbacks. */

function localModelErrorMessage(error: unknown, t: TFunction): string {
	return apiErrorMessage(error, t("pages.models.local.errors.unexpected", "Unexpected local model error"));
}

export function ModelManagement() {
	const { t } = useTranslation();
	const queryClient = useQueryClient();
	const { confirm } = useConfirm();

	// Reads run through the generated hey-api `*Options()` (which wire the shared axios instance + TanStack Query
	// AbortSignal automatically); a zod response-shape failure throws a ZodError the shared error sinks handle.
	// The list query keeps the generated response envelope and maps its optional-field items to the strict view-models in a memo. Invalidation uses the generated query-key
	// factories so every cached variant of an endpoint refetches.
	const {
		data: modelsResponse,
		isLoading: modelsIsLoading,
		error: modelsError,
		refetch: modelsRefetch,
		isFetching: modelsIsFetching,
	} = useQuery(listLocalModelsOptions());
	const runtimesQuery = useRuntimes();
	const runtimeModelsQuery = useRuntimeModels();
	const simple = useUiMode() === "simple";
	const runtimes = useMemo(() => runtimesQuery.data?.runtimes ?? [], [runtimesQuery.data]);
	// One list over every runtime. External-provider registrations ride the model list so the chat picker can offer
	// them, but this page is the model STORE: Set default / Delete / Reset mean nothing for a remote endpoint, so the
	// mapper leaves them out and no action here can address one. Simple mode lists only models of ready runtimes.
	const modelViewModels = useMemo(() => {
		const rows = toInstalledModelRows(modelsResponse?.items ?? [], runtimeModelsQuery.data?.models ?? [], runtimes);
		if (!simple) {
			return rows;
		}
		return rows.filter((row) => {
			const runtime = runtimes.find((candidate) => candidate.runtimeId === row.runtimeId);
			return runtime === undefined || runtimeAvailability(runtime) === "ready";
		});
	}, [modelsResponse, runtimeModelsQuery.data, runtimes, simple]);
	const installedStates = useMemo(
		() => new Map((runtimeModelsQuery.data?.models ?? []).map((model) => [model.routingModelId, model.state])),
		[runtimeModelsQuery.data],
	);

	const detailsDialog = useModelDetailsDialog((name) =>
		modelViewModels.some((model) => model.modelName === name && model.offered),
	);
	const acquisition = useGgufAcquisitionFlow();
	const runtimeAcquisition = useRuntimeAcquisition();
	const strata = runtimes.find((runtime) => runtime.runtimeId === STRATA_RUNTIME_ID);
	// The tested GGUF's fit on this machine, shown on its catalog row. A loading or failed read shows no badge.
	const testedModelsQuery = useTestedCatalogModels(nodeCapabilities.modelFit);
	const testedFit = useMemo(
		() => new Map((testedModelsQuery.data ?? []).map((model) => [model.id, model.fitVerdict])),
		[testedModelsQuery.data],
	);
	const inspectRuntimeName =
		runtimes.find((runtime) => runtime.runtimeId === runtimeAcquisition.target?.runtimeId)?.displayName ??
		runtimeAcquisition.target?.runtimeId ??
		"";

	const detailsModelName = detailsDialog.modelName;
	const invalidateList = useCallback(() => queryClient.invalidateQueries({ queryKey: listLocalModelsQueryKey() }), [queryClient]);
	const invalidateRuntimeModels = useCallback(
		() => queryClient.invalidateQueries({ queryKey: listRuntimeModelsQueryKey() }),
		[queryClient],
	);
	const invalidateListAndDetails = useCallback(
		() =>
			Promise.all([
				invalidateList(),
				invalidateRuntimeModels(),
				queryClient.invalidateQueries({
					queryKey: getLocalModelDetailsQueryKey({ path: { modelName: detailsModelName ?? "" } }),
				}),
			]).then(() => undefined),
		[invalidateList, invalidateRuntimeModels, queryClient, detailsModelName],
	);

	const selectMutation = useMutation({
		...selectLocalModelMutation(),
		onSuccess: async (selection) => {
			toast.success(t("pages.models.local.setDefaultSuccess", { name: withoutRuntimeScheme(selection.selectedModelName ?? "") }));
			await invalidateListAndDetails();
		},
		onError: (error) => toast.error(localModelErrorMessage(error, t)),
	});

	const deleteMutation = useMutation({
		...deleteLocalModelMutation(),
		onSuccess: async (response) => {
			toast.success(t("pages.models.local.deleteSuccess", { name: withoutRuntimeScheme(response.modelName ?? "") }));
			detailsDialog.clear();
			await invalidateListAndDetails();
		},
		onError: (error) => toast.error(localModelErrorMessage(error, t)),
	});

	const setKindMutation = useMutation({
		...putModelKindMutation(),
		// Invalidate the list so the row reflects the effective kind, not the override response.
		onSuccess: async () => {
			await invalidateList();
		},
		onError: (error) => toast.error(localModelErrorMessage(error, t)),
	});

	const resetKindMutation = useMutation({
		...deleteModelKindMutation(),
		onSuccess: async () => {
			await invalidateList();
		},
		onError: (error) => toast.error(localModelErrorMessage(error, t)),
	});

	// The load test runs in the background; the list polls until its row settles.
	const verifyMutation = useMutation({
		...verifyRuntimeModelMutation(),
		onSuccess: async () => {
			toast.success(t("pages.models.local.verifyStarted"));
			await invalidateRuntimeModels();
		},
		onError: (error) => toast.error(apiErrorMessage(error, t("pages.models.local.verifyError"))),
	});

	const cancelPreparation = useMutation({
		...cancelRuntimeModelDownloadMutation(),
		onSuccess: invalidateRuntimeModels,
		onError: (error) => toast.error(apiErrorMessage(error, t("pages.models.strata.cancelError"))),
	});

	const resumeMutation = useMutation({
		...downloadRuntimeModelMutation(),
		onSuccess: async (response) => {
			toast.success(response.message?.trim() || t("pages.models.local.resumeStarted"));
			await invalidateRuntimeModels();
		},
		onError: (error) => toast.error(apiErrorMessage(error, t("pages.models.local.resumeError"))),
	});

	// Action errors surface via each mutation's onError toast above (no inline banner).
	const isActionPending =
		selectMutation.isPending ||
		deleteMutation.isPending ||
		cancelPreparation.isPending ||
		setKindMutation.isPending ||
		resetKindMutation.isPending ||
		verifyMutation.isPending ||
		resumeMutation.isPending;
	const detailsModel = modelViewModels.find((model) => model.modelName === detailsModelName);

	const confirmDelete = useCallback(
		async (modelName: string) => {
			const model = modelViewModels.find((row) => row.modelName === modelName);
			const preparations = runtimeModelsQuery.data?.localPreparations ?? [];
			const original =
				model?.runtimeId === LLAMACPP_RUNTIME_ID
					? preparations.find((item) => item.sourceArtifactKey === model.artifactKey && item.removalConfirmation)
					: undefined;
			const derived = model?.runtimeId === STRATA_RUNTIME_ID;
			const registration = derived ? preparations.find((item) => item.artifactKey === model.artifactKey) : undefined;
			const name = model?.displayName || withoutRuntimeScheme(modelName);
			let description = t(
				"pages.models.local.delete.description",
				"Delete '{{name}}' from the local model store? This cannot be undone.",
				{ name },
			);
			if (derived) {
				description =
					registration?.prepared && registration.registrations === 1
						? t("pages.models.strata.deletePrepared", { name, size: formatBytes(registration.derivedBytes) })
						: t("pages.models.strata.detach", { name });
			} else if (original) {
				description =
					original.reclaimableBytes > 0
						? t("pages.models.strata.deleteOriginal", {
								name,
								size: formatBytes(original.reclaimableBytes),
								count: original.registrations,
							})
						: t("pages.models.strata.deleteAlias", { name });
			}
			const confirmed = await confirm({
				title: t("pages.models.local.delete.title", "Delete model"),
				description,
				confirmationText: t("common.delete", "Delete"),
				cancellationText: t("common.cancel", "Cancel"),
			});

			if (confirmed) {
				deleteMutation.mutate(
					original?.removalConfirmation
						? { path: { modelName }, query: { confirmedPreparation: original.removalConfirmation } }
						: { path: { modelName } },
				);
			}
		},
		[confirm, deleteMutation, modelViewModels, runtimeModelsQuery.data, t],
	);

	return (
		<PageShell>
			<PageHeader
				icon={<IconBoxMultiple size={24} />}
				title={t("pages.models.local.title", "Model management")}
				subtitle={t("pages.models.local.subtitle", "List, select, and delete installed local models.")}
				data-tour="models-overview"
				actions={
					<>
						<RuntimeVersionsButton runtimes={runtimes} />
						{acquisition.importCapability.data?.available ? (
							<Button variant="light" leftSection={<IconFileImport size={16} />} onClick={acquisition.openImportModal}>
								{t("pages.models.gguf.import.action", "Import model")}
							</Button>
						) : null}
						<Button
							variant="subtle"
							leftSection={<IconRefresh size={16} />}
							onClick={() => Promise.all([modelsRefetch(), runtimeModelsQuery.refetch()])}
							disabled={modelsIsFetching}
						>
							{t("common.refresh", "Refresh")}
						</Button>
					</>
				}
			/>

			{modelsIsLoading ? (
				<Group gap="sm">
					<Loader size="sm" />
					<Text c="dimmed">{t("pages.models.local.loading", "Loading local models…")}</Text>
				</Group>
			) : null}

			{modelsError ? <InlineErrorAlert message={localModelErrorMessage(modelsError, t)} /> : null}
			{runtimeModelsQuery.error ? <InlineErrorAlert message={localModelErrorMessage(runtimeModelsQuery.error, t)} /> : null}
			{(runtimeModelsQuery.data?.runtimes ?? []).map((problem) => (
				<Fragment key={problem.runtimeId}>
					{problem.listError ? <InlineErrorAlert message={problem.listError} /> : null}
					{problem.recordsError ? <InlineErrorAlert message={problem.recordsError} /> : null}
					{problem.unrecordedDirectories.length > 0 ? (
						<Alert
							color="yellow"
							title={t("pages.models.local.unrecorded.title")}
							data-testid={`runtime-unrecorded-${problem.runtimeId}`}
						>
							<Text size="sm">{t("pages.models.local.unrecorded.remedy")}</Text>
							<List size="sm">
								{problem.unrecordedDirectories.map((directory) => (
									<List.Item key={directory}>
										<Text size="sm" ff="monospace">
											{directory}
										</Text>
									</List.Item>
								))}
							</List>
						</Alert>
					) : null}
				</Fragment>
			))}

			{/* A failed first read says nothing about what is installed, so it must not render as the empty list. */}
			{modelsError && !modelsResponse ? null : (
				<SectionCard title={t("pages.models.local.installedTitle", "Installed models")} icon={<IconRobot size={22} />}>
					<InstalledModelsTable
						models={modelViewModels}
						isActionPending={isActionPending}
						runtimeStatesLoading={runtimeModelsQuery.isPending}
						onOpenDetails={detailsDialog.open}
						onSetDefault={(modelName) => selectMutation.mutate({ body: { modelName } })}
						onDelete={confirmDelete}
						onResetKind={(modelName) => resetKindMutation.mutate({ path: { modelName } })}
						onVerify={(modelId) => verifyMutation.mutate({ body: { modelId } })}
						onResumeDownload={(modelId) => resumeMutation.mutate({ body: { modelId } })}
					/>
				</SectionCard>
			)}

			<DownloadProgressPanel
				inFlight={acquisition.inFlightDownloads}
				downloadStatuses={acquisition.downloadStatuses}
				onCancel={acquisition.handleCancelDownload}
				cancellingModelName={acquisition.cancellingModelName}
			/>

			<ImportProgressPanel
				operations={acquisition.importStatuses}
				onCancel={acquisition.handleCancelImport}
				cancellingOperationId={acquisition.cancellingOperationId}
			/>

			{strata && runtimeModelsQuery.data ? (
				<StrataPreparationPanel
					runtime={strata}
					models={runtimeModelsQuery.data}
					onAdd={runtimeAcquisition.confirmAdd}
					onCancel={(modelId) => cancelPreparation.mutate({ body: { modelId } })}
					pending={runtimeAcquisition.isAdding || isActionPending}
				/>
			) : null}

			<RuntimeModelSearch
				runtimes={runtimes.filter((runtime) => runtime.runtimeId !== STRATA_RUNTIME_ID)}
				simple={simple}
				result={runtimeAcquisition.search.data}
				isSearching={runtimeAcquisition.search.isFetching}
				error={runtimeAcquisition.search.error}
				query={runtimeAcquisition.query}
				onSearch={runtimeAcquisition.setQuery}
				installedStates={installedStates}
				testedFit={testedFit}
				addingCatalogId={runtimeAcquisition.addingCatalogId}
				onInspect={runtimeAcquisition.openInspect}
				onAddCurated={runtimeAcquisition.addCurated}
			/>

			<ModelDetailsDialog
				opened={detailsDialog.opened}
				onClose={detailsDialog.close}
				model={detailsModel}
				installedModels={modelViewModels}
				details={detailsDialog.details}
				detailsLoading={detailsDialog.isFetching}
				detailsError={detailsDialog.error}
				showLaunchOptions={detailsModel?.runtime != null}
				offered={detailsModel?.offered ?? true}
				isActionPending={isActionPending}
				modelFitEnabled={nodeCapabilities.modelFit}
				onSetKind={(modelName, kind) => setKindMutation.mutate({ path: { modelName }, body: { kind } })}
				onResetKind={(modelName) => resetKindMutation.mutate({ path: { modelName } })}
			/>

			<RuntimeInspectDialog
				opened={runtimeAcquisition.target !== null}
				onClose={runtimeAcquisition.closeInspect}
				runtimeName={inspectRuntimeName}
				repo={runtimeAcquisition.target?.repo ?? ""}
				inspection={runtimeAcquisition.inspection}
				error={runtimeAcquisition.inspectError}
				preferredLabel={runtimeAcquisition.target?.preferredLabel}
				isAdding={runtimeAcquisition.isAdding}
				onConfirm={runtimeAcquisition.confirmAdd}
			/>

			<GgufImportDialog
				opened={acquisition.importModalOpened}
				onClose={acquisition.closeImportModal}
				onStarted={() => toast.success(t("pages.models.gguf.import.started", "Import started."))}
			/>
		</PageShell>
	);
}
