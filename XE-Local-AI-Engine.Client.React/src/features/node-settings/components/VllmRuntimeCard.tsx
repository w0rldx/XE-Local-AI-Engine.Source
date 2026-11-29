import {
	Alert,
	Badge,
	Button,
	Card,
	Code,
	Group,
	List,
	Loader,
	Progress,
	ScrollArea,
	Stack,
	Text,
	ThemeIcon,
	Title,
} from "@mantine/core";
import {
	IconAlertTriangle,
	IconCircleCheck,
	IconCircleX,
	IconDownload,
	IconPlayerStop,
	IconPlus,
	IconTrash,
} from "@tabler/icons-react";
import { useEffect, useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type {
	XeLocalAiEngineClientEndpointsVllmV1VllmGpuResponse as VllmGpu,
	XeLocalAiEngineClientEndpointsVllmV1VllmModelResponse as VllmModel,
	XeLocalAiEngineClientEndpointsVllmV1VllmStatusResponse as VllmStatus,
} from "@/core/api/generated";
import { formatBytes, formatOneDecimal } from "@/core/formatting/BytesFormatting";
import { DialogShell } from "@/core/ui/components/DialogShell/DialogShell";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { toast } from "@/core/ui/notifications/Toast";
import { VllmCustomModelPanel } from "@/features/node-settings/components/VllmCustomModelPanel";
import { VllmCustomModelReport } from "@/features/node-settings/components/VllmCustomModelReport";
import {
	useCancelVllmRuntimeInstall,
	useDeleteVllmModel,
	useDownloadVllmModel,
	useInstallVllmRuntime,
	useRemoveVllmRuntime,
	useStopVllmServer,
	useVerifyVllmModel,
	useVllmStatus,
} from "@/features/node-settings/queries/useVllm";

const translationPrefix = "pages.nodeSettings.vllm";

// The wire values are plain strings, so an unknown one (a newer node) falls back to its raw name.
const stateColors: Readonly<Record<string, string>> = {
	Unsupported: "gray",
	NotInstalled: "gray",
	Installing: "blue",
	Removing: "blue",
	Ready: "green",
	UpdateRequired: "yellow",
	RepairRequired: "orange",
	Failed: "red",
};
const serverPhaseColors: Readonly<Record<string, string>> = {
	Stopped: "gray",
	Starting: "blue",
	Ready: "green",
	Draining: "blue",
	StopUnverified: "red",
};
const knownPhases = new Set(["Idle", "AcquiringUv", "InstallingPackages", "Verifying", "Ready", "Failed", "Removing"]);
const knownModelStates = new Set([
	"NotDownloaded",
	"Downloading",
	"Interrupted",
	"Downloaded",
	"Deleting",
	"Missing",
	"Superseded",
	"Invalid",
]);
const knownPrerequisites = new Set(["platform", "nvidia-gpu", "nvidia-driver", "free-disk", "lockfile", "c-compiler"]);
const installableStates = new Set(["NotInstalled", "Failed", "RepairRequired", "UpdateRequired"]);
const stoppablePhases = new Set(["Starting", "Ready", "Draining", "StopUnverified"]);

type ConfirmAction =
	| { readonly kind: "remove" }
	| { readonly kind: "forceStop" }
	| { readonly kind: "delete"; readonly model: VllmModel };

function known(set: ReadonlySet<string> | Readonly<Record<string, string>>, value: string): boolean {
	return set instanceof Set ? set.has(value) : Object.hasOwn(set, value);
}

// Compute capabilities are "major.minor" with a one-digit minor, so a numeric compare orders them ("8.9" < "12.0").
function gpuTooOld(gpu: VllmGpu | null | undefined, model: VllmModel): boolean {
	return gpu != null && Number.parseFloat(gpu.computeCapability) < Number.parseFloat(model.minComputeCapability);
}

// A model with a record on this node; an unsupported node (its GPU or driver gone) still lists these, so their weights can be deleted.
function isRecorded(model: VllmModel): boolean {
	return model.state !== "NotDownloaded";
}

// The row's element id, so the add panel can bring an already-added or catalog model into view.
const modelRowId = (id: string): string => `vllm-model-row-${id}`;

// Seconds since the server began starting, ticking once a second while it starts: the start can take minutes (a first
// compile), and a static badge for that long reads as a hang. The interval syncs with the clock, an external system.
function useStartingSeconds(startedAtUtc: string | null | undefined, active: boolean): number {
	const [now, setNow] = useState(() => Date.now());
	useEffect(() => {
		if (!active) {
			return;
		}
		const handle = window.setInterval(() => setNow(Date.now()), 1000);
		return () => window.clearInterval(handle);
	}, [active]);
	return active && startedAtUtc ? Math.max(0, Math.floor((now - Date.parse(startedAtUtc)) / 1000)) : 0;
}

/**
 * The optional managed vLLM runtime: its platform/GPU prerequisites and install, the one supervised server, and the
 * catalog models with download, per-node verification and delete. A model is offered in chat only once verified here.
 */
export function VllmRuntimeCard() {
	const { t } = useTranslation();
	const status = useVllmStatus();
	const install = useInstallVllmRuntime();
	const cancel = useCancelVllmRuntimeInstall();
	const remove = useRemoveVllmRuntime();
	const download = useDownloadVllmModel();
	const verify = useVerifyVllmModel();
	const deleteModel = useDeleteVllmModel();
	const stop = useStopVllmServer();
	// The action survives the dialog closing, so the title does not flip mid close-animation.
	const [confirmAction, setConfirmAction] = useState<ConfirmAction>({ kind: "remove" });
	const [confirmOpen, setConfirmOpen] = useState(false);
	const [addOpen, setAddOpen] = useState(false);
	// Like the confirm action, the edited model survives the dialog closing so its form does not vanish mid-animation.
	const [editModel, setEditModel] = useState<VllmModel | null>(null);
	const [editOpen, setEditOpen] = useState(false);

	const data = status.data;
	const server = data?.server;
	const startingSeconds = useStartingSeconds(server?.startedAtUtc, server?.phase === "Starting");

	const onError =
		(key: string) =>
		(error: unknown): void => {
			toast.error(apiErrorMessage(error, t(`${translationPrefix}.${key}`)));
		};

	const openConfirm = (action: ConfirmAction): void => {
		setConfirmAction(action);
		setConfirmOpen(true);
	};
	const confirm = (): void => {
		setConfirmOpen(false);
		if (confirmAction.kind === "remove") {
			remove.mutate({}, { onError: onError("removeError") });
		} else if (confirmAction.kind === "forceStop") {
			stop.mutate({ query: { force: true } }, { onError: onError("server.stopError") });
		} else {
			deleteModel.mutate({ path: { id: confirmAction.model.id } }, { onError: onError("models.deleteError") });
		}
	};

	const label = (group: string, set: ReadonlySet<string> | Readonly<Record<string, string>>, value: string): string =>
		known(set, value) ? t(`${translationPrefix}.${group}.${value}`) : value;
	const modelName = (id: string | null | undefined): string =>
		data?.models.find((model) => model.id === id)?.displayName ?? id ?? "";

	const renderPrerequisites = (current: VllmStatus) => (
		<Stack gap={4}>
			<Text fw={500} size="sm">
				{t(`${translationPrefix}.prerequisitesTitle`)}
			</Text>
			<List spacing={4} size="sm">
				{current.prerequisites.map((item) => (
					<List.Item
						key={item.key}
						icon={
							<ThemeIcon color={item.satisfied ? "green" : "red"} size={20} radius="xl" variant="light">
								{item.satisfied ? <IconCircleCheck size={14} /> : <IconCircleX size={14} />}
							</ThemeIcon>
						}
					>
						<Text span={true} fw={500}>
							{label("prerequisites", knownPrerequisites, item.key)}
						</Text>{" "}
						<Text span={true} c="dimmed">
							{item.detail}
						</Text>
					</List.Item>
				))}
			</List>
		</Stack>
	);

	const renderRuntime = (current: VllmStatus) => {
		const installing = current.isRunning || current.state === "Installing";
		const busy = installing || current.state === "Removing" || install.isPending || remove.isPending;
		return (
			<Stack gap="sm" data-testid="vllm-runtime">
				{current.installed ? (
					<Text size="sm">
						{t(`${translationPrefix}.installed`, {
							vllm: current.installed.vllmVersion,
							torch: current.installed.torchVersion,
							cuda: current.installed.torchCudaVersion,
							python: current.installed.pythonVersion,
						})}
					</Text>
				) : null}
				{renderPrerequisites(current)}
				{current.installed ? null : (
					<Text size="sm">{t(`${translationPrefix}.diskFootprint`, { footprint: current.diskFootprint })}</Text>
				)}
				{installing ? (
					<Group gap="xs">
						<Loader size="xs" />
						<Text size="sm" data-testid="vllm-install-phase">
							{label("phases", knownPhases, current.phase)}
						</Text>
					</Group>
				) : null}
				{current.sanitizedError ? (
					<InlineErrorAlert title={t(`${translationPrefix}.installFailed`)} message={current.sanitizedError} />
				) : null}
				{current.logLines.length > 0 ? (
					<ScrollArea.Autosize mah={220} type="auto">
						<Code block={true}>{current.logLines.join("\n")}</Code>
					</ScrollArea.Autosize>
				) : null}
				<Group gap="sm">
					{installing ? (
						<Button
							variant="light"
							loading={cancel.isPending}
							onClick={() => cancel.mutate({}, { onError: onError("cancelError") })}
						>
							{t(`${translationPrefix}.cancel`)}
						</Button>
					) : null}
					{!installing && installableStates.has(current.state) ? (
						<Button
							leftSection={<IconDownload size={16} />}
							// A repair may only rename the parked runtime back, which needs no install headroom; the server refuses otherwise.
							disabled={busy || (!current.canInstall && current.state !== "RepairRequired")}
							loading={install.isPending}
							onClick={() => install.mutate({}, { onError: onError("installError") })}
						>
							{t(`${translationPrefix}.${current.state === "UpdateRequired" ? "update" : "install"}`)}
						</Button>
					) : null}
					{current.installed && !installing ? (
						<Button
							color="red"
							variant="light"
							leftSection={<IconTrash size={16} />}
							disabled={busy}
							loading={remove.isPending}
							onClick={() => openConfirm({ kind: "remove" })}
						>
							{t(`${translationPrefix}.remove`)}
						</Button>
					) : null}
				</Group>
			</Stack>
		);
	};

	const renderServer = (current: VllmStatus) => {
		const { server: state } = current;
		const detail =
			state.phase === "Starting"
				? t(`${translationPrefix}.server.starting`, { model: modelName(state.modelId), seconds: startingSeconds })
				: state.phase === "Ready"
					? t(`${translationPrefix}.server.running`, { model: modelName(state.modelId), count: state.leases })
					: null;
		return (
			<Stack gap="xs" data-testid="vllm-server">
				<Group gap="sm">
					<Title order={3} size="h5">
						{t(`${translationPrefix}.server.title`)}
					</Title>
					<Badge color={known(serverPhaseColors, state.phase) ? serverPhaseColors[state.phase] : "gray"}>
						{label("server.phases", serverPhaseColors, state.phase)}
					</Badge>
				</Group>
				{detail ? <Text size="sm">{detail}</Text> : null}
				{state.lastFailure ? (
					<InlineErrorAlert title={t(`${translationPrefix}.server.lastFailure`)} message={state.lastFailure} />
				) : null}
				{state.lastFailureTail ? (
					<details data-testid="vllm-server-tail">
						<summary>
							<Text span={true} size="sm">
								{t(`${translationPrefix}.server.tail`)}
							</Text>
						</summary>
						<ScrollArea.Autosize mah={220} type="auto">
							<Code block={true}>{state.lastFailureTail}</Code>
						</ScrollArea.Autosize>
					</details>
				) : null}
				{stoppablePhases.has(state.phase) ? (
					<Group>
						<Button
							color="red"
							variant="light"
							leftSection={<IconPlayerStop size={16} />}
							loading={stop.isPending}
							onClick={() =>
								state.leases > 0
									? openConfirm({ kind: "forceStop" })
									: stop.mutate({ query: { force: false } }, { onError: onError("server.stopError") })
							}
						>
							{t(`${translationPrefix}.server.stop`)}
						</Button>
					</Group>
				) : null}
			</Stack>
		);
	};

	const renderModel = (current: VllmStatus, model: VllmModel) => {
		const tooOld = gpuTooOld(current.gpu, model);
		const downloaded = model.state === "Downloaded";
		return (
			<Stack gap={4} key={model.id} id={modelRowId(model.id)} data-testid={`vllm-model-${model.id}`}>
				<Group gap="sm">
					<Text fw={500}>{model.displayName}</Text>
					<Badge variant="light" color={model.state === "Invalid" ? "red" : "gray"}>
						{label("models.states", knownModelStates, model.state)}
					</Badge>
					{model.isCustom ? (
						<Badge variant="outline" color="gray">
							{t(`${translationPrefix}.custom.badge`)}
						</Badge>
					) : null}
					{model.isCustom && !model.isTrustedPublisher ? (
						<Badge color="orange" variant="light" leftSection={<IconAlertTriangle size={12} />}>
							{t(`${translationPrefix}.custom.untrustedPublisher`)}
						</Badge>
					) : null}
					{model.verifying ? (
						<Badge color="blue">{t(`${translationPrefix}.models.verifying`)}</Badge>
					) : downloaded && model.verified ? (
						<Badge color="green">{t(`${translationPrefix}.models.verified`)}</Badge>
					) : downloaded && model.lastFailure ? (
						<Badge color="red">{t(`${translationPrefix}.models.verifyFailed`)}</Badge>
					) : downloaded ? (
						<Badge color="gray">{t(`${translationPrefix}.models.notVerified`)}</Badge>
					) : null}
					{downloaded && model.verified && model.budgetSupported ? (
						<Badge variant="light" color="teal">
							{t(`${translationPrefix}.models.budgetSupported`)}
						</Badge>
					) : null}
				</Group>
				<Text size="sm" c="dimmed">
					{t(`${translationPrefix}.models.facts`, {
						size: formatBytes(model.approxDownloadBytes),
						vram: formatOneDecimal(model.gpuMemoryGiB),
						// A repo that declares no license arrives as null.
						license: model.license ?? t(`${translationPrefix}.custom.noLicense`),
					})}
				</Text>
				{tooOld ? (
					<Text size="sm" c="orange">
						{t(`${translationPrefix}.models.needsComputeCapability`, { capability: model.minComputeCapability })}
					</Text>
				) : null}
				{model.state === "Downloading" && model.totalBytes ? (
					<Stack gap={2}>
						<Progress value={((model.downloadedBytes ?? 0) / model.totalBytes) * 100} size="sm" />
						<Text size="xs" c="dimmed">
							{t(`${translationPrefix}.models.progress`, {
								done: formatBytes(model.downloadedBytes ?? 0),
								total: formatBytes(model.totalBytes),
							})}
						</Text>
					</Stack>
				) : null}
				{model.state === "Missing" ? (
					<Text size="sm" c="orange">
						{t(`${translationPrefix}.models.missingHint`)}
					</Text>
				) : null}
				{model.state === "Superseded" ? (
					<Text size="sm" c="orange">
						{t(`${translationPrefix}.models.supersededHint`)}
					</Text>
				) : null}
				{model.lastFailure ? (
					<Text size="sm" c="red">
						{model.lastFailure}
					</Text>
				) : null}
				<Group gap="sm">
					{current.supported && (model.state === "NotDownloaded" || model.state === "Interrupted") ? (
						<Button
							size="xs"
							variant="light"
							disabled={tooOld}
							loading={download.isPending && download.variables?.path.id === model.id}
							onClick={() => download.mutate({ path: { id: model.id } }, { onError: onError("models.downloadError") })}
						>
							{t(`${translationPrefix}.models.download`)}
						</Button>
					) : null}
					{current.supported && downloaded ? (
						<Button
							size="xs"
							variant="light"
							disabled={model.verifying || tooOld || current.state !== "Ready"}
							loading={verify.isPending && verify.variables?.path.id === model.id}
							onClick={() => verify.mutate({ path: { id: model.id } }, { onError: onError("models.verifyError") })}
						>
							{t(`${translationPrefix}.models.verify`)}
						</Button>
					) : null}
					{current.supported && current.gpu && model.isCustom && (downloaded || model.state === "Interrupted") ? (
						<Button
							size="xs"
							variant="light"
							disabled={model.verifying}
							onClick={() => {
								setEditModel(model);
								setEditOpen(true);
							}}
						>
							{t(`${translationPrefix}.custom.edit`)}
						</Button>
					) : null}
					{downloaded || ["Interrupted", "Missing", "Superseded", "Invalid"].includes(model.state) ? (
						<Button
							size="xs"
							color="red"
							variant="light"
							disabled={model.verifying}
							loading={deleteModel.isPending && deleteModel.variables?.path.id === model.id}
							onClick={() => openConfirm({ kind: "delete", model })}
						>
							{t(`${translationPrefix}.models.delete`)}
						</Button>
					) : null}
					{model.state === "Deleting" ? (
						// A delete that did not finish stays Deleting; polling never replays it, so the operator retries the same idempotent delete.
						<Button
							size="xs"
							color="red"
							variant="light"
							disabled={deleteModel.isPending}
							loading={deleteModel.isPending && deleteModel.variables?.path.id === model.id}
							onClick={() => deleteModel.mutate({ path: { id: model.id } }, { onError: onError("models.deleteError") })}
						>
							{t(`${translationPrefix}.models.retryDelete`)}
						</Button>
					) : null}
				</Group>
			</Stack>
		);
	};

	const renderModels = (current: VllmStatus) => (
		<Stack gap="sm" data-testid="vllm-models">
			<Group justify="space-between">
				<Title order={3} size="h5">
					{t(`${translationPrefix}.models.title`)}
				</Title>
				{current.supported ? (
					<Button size="xs" variant="light" leftSection={<IconPlus size={14} />} onClick={() => setAddOpen(true)}>
						{t(`${translationPrefix}.custom.add`)}
					</Button>
				) : null}
			</Group>
			<Text size="sm" c="dimmed">
				{t(`${translationPrefix}.models.pickerNote`)}
			</Text>
			{current.modelRecordsError ? (
				<Alert color="yellow" title={t(`${translationPrefix}.models.recordsError`)}>
					{current.modelRecordsError}
				</Alert>
			) : null}
			{current.managedConnectionSuppressed ? (
				<Alert color="yellow" data-testid="vllm-connection-suppressed">
					{t(`${translationPrefix}.models.connectionSuppressed`)}
				</Alert>
			) : null}
			{current.unrecordedDirectories.length > 0 ? (
				<Alert color="yellow" title={t(`${translationPrefix}.models.unrecorded`)} data-testid="vllm-unrecorded">
					<Text size="sm">{t(`${translationPrefix}.models.unrecordedRemedy`)}</Text>
					<List size="sm">
						{current.unrecordedDirectories.map((directory) => (
							<List.Item key={directory}>
								<Text size="sm" ff="monospace">
									{directory}
								</Text>
							</List.Item>
						))}
					</List>
				</Alert>
			) : null}
			{(current.supported ? current.models : current.models.filter(isRecorded)).map((model) => renderModel(current, model))}
		</Stack>
	);

	const confirmKey =
		confirmAction.kind === "remove"
			? "removeConfirm"
			: confirmAction.kind === "forceStop"
				? "server.forceStopConfirm"
				: "models.deleteConfirm";
	// An added model's delete also drops its definition, so using it again means adding it again.
	const confirmBodyKey =
		confirmAction.kind === "delete" && confirmAction.model.isCustom ? "models.deleteCustomConfirmBody" : `${confirmKey}Body`;

	const showModel = (id: string): void => {
		setAddOpen(false);
		document.getElementById(modelRowId(id))?.scrollIntoView({ block: "center" });
	};

	return (
		<Card withBorder={true} radius="md" p="lg" data-testid="vllm-runtime-card">
			<Stack gap="md">
				<Group gap="sm">
					<Title order={2} size="h4">
						{t(`${translationPrefix}.title`)}
					</Title>
					{data ? (
						<Badge color={known(stateColors, data.state) ? stateColors[data.state] : "gray"} data-testid="vllm-state">
							{label("states", stateColors, data.state)}
						</Badge>
					) : null}
				</Group>
				<Text size="sm" c="dimmed">
					{t(`${translationPrefix}.description`)}
				</Text>

				{status.isLoading ? (
					<Group gap="sm" role="status" aria-live="polite">
						<Loader size="sm" />
						<Text c="dimmed">{t(`${translationPrefix}.loading`)}</Text>
					</Group>
				) : null}
				{status.error ? <InlineErrorAlert message={apiErrorMessage(status.error, t(`${translationPrefix}.loadError`))} /> : null}

				{data && !data.supported ? (
					<Stack gap="sm" data-testid="vllm-unsupported">
						<Alert color="gray" title={t(`${translationPrefix}.unsupportedTitle`)}>
							{data.reason}
						</Alert>
						{renderPrerequisites(data)}
					</Stack>
				) : null}
				{data && !data.supported && data.models.some(isRecorded) ? renderModels(data) : null}
				{data?.supported ? (
					<>
						{data.reason ? (
							<Text size="sm" c="dimmed">
								{data.reason}
							</Text>
						) : null}
						{renderRuntime(data)}
						{renderServer(data)}
						{renderModels(data)}
					</>
				) : null}
			</Stack>

			<DialogShell
				opened={confirmOpen}
				onClose={() => setConfirmOpen(false)}
				title={t(`${translationPrefix}.${confirmKey}Title`)}
				size="sm"
				enableFullScreenToggle={false}
				data-testid="vllm-confirm"
				footer={
					<>
						<Button variant="default" onClick={() => setConfirmOpen(false)}>
							{t("common.cancel")}
						</Button>
						<Button color="red" onClick={confirm}>
							{t(`${translationPrefix}.${confirmKey}`)}
						</Button>
					</>
				}
			>
				<Text size="sm">
					{t(`${translationPrefix}.${confirmBodyKey}`, {
						model: confirmAction.kind === "delete" ? confirmAction.model.displayName : "",
					})}
				</Text>
			</DialogShell>

			<DialogShell
				opened={addOpen}
				onClose={() => setAddOpen(false)}
				title={t(`${translationPrefix}.custom.add`)}
				size="xl"
				data-testid="vllm-custom-add"
			>
				<VllmCustomModelPanel gpu={data?.gpu} modelName={modelName} onShowModel={showModel} onAdded={() => setAddOpen(false)} />
			</DialogShell>
			<DialogShell
				opened={editOpen}
				onClose={() => setEditOpen(false)}
				title={t(`${translationPrefix}.custom.editTitle`, { model: editModel?.displayName ?? "" })}
				size="lg"
				data-testid="vllm-custom-edit"
			>
				{editModel ? (
					<VllmCustomModelReport
						key={editModel.id}
						model={editModel}
						gpuTotalMiB={data?.gpu?.memoryTotalMiB ?? 0}
						onDone={() => setEditOpen(false)}
					/>
				) : null}
			</DialogShell>
		</Card>
	);
}
