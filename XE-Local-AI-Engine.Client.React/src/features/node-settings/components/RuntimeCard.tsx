import { Alert, Badge, Button, Card, Code, Group, List, Loader, ScrollArea, Stack, Text, ThemeIcon, Title } from "@mantine/core";
import { IconCircleCheck, IconCircleX, IconDownload, IconPlayerStop, IconTrash } from "@tabler/icons-react";
import { useEffect, useState } from "react";
import { useTranslation } from "react-i18next";

import { ApiError } from "@/core/api/errors/ApiError";
import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type {
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeManagementAction as RuntimeManagementAction,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeServerResponse as RuntimeServer,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeSetupResponse as RuntimeSetup,
} from "@/core/api/generated";
import { RuntimeVersionsButton } from "@/core/runtimes/components/RuntimeVersionsButton";
import { STRATA_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";
import { useRuntimes } from "@/core/runtimes/queries/useRuntimes";
import { DialogShell } from "@/core/ui/components/DialogShell/DialogShell";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { toast } from "@/core/ui/notifications/Toast";
import { useRuntimeAction } from "@/core/runtimes/queries/useRuntimeAction";

const prefix = "pages.nodeSettings.runtimeCards";

// The wire values are plain strings, so an unknown one (a newer node) falls back to its raw name.
const stateColors: Readonly<Record<string, string>> = {
	Unsupported: "gray",
	NotInstalled: "gray",
	Installing: "blue",
	Removing: "blue",
	Ready: "green",
	UpdateAvailable: "teal",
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
	Preparing: "blue",
	Tokenizer: "blue",
	Splitting: "blue",
	Packing: "blue",
	Profiling: "blue",
	Verifying: "blue",
};
const knownPhases = new Set([
	"Idle",
	"AcquiringUv",
	"InstallingPackages",
	"Verifying",
	"Ready",
	"Failed",
	"Removing",
	"DetectingGpu",
	"Downloading",
	"Extracting",
]);
const knownPrerequisites = new Set(["platform", "nvidia-gpu", "nvidia-driver", "free-disk", "lockfile", "c-compiler"]);
const knownDescriptions = new Set(["llamacpp", "vllm", STRATA_RUNTIME_ID]);
const installableStates = new Set(["NotInstalled", "Failed", "RepairRequired", "UpdateRequired", "UpdateAvailable"]);
const stoppablePhases = new Set(Object.keys(serverPhaseColors).filter((phase) => phase !== "Stopped"));

function known(set: ReadonlySet<string> | Readonly<Record<string, string>>, value: string): boolean {
	return set instanceof Set ? set.has(value) : Object.hasOwn(set, value);
}

// A stop the node refused because a turn holds the server (it gained a lease after this card last polled).
function isBusyRefusal(error: unknown): boolean {
	return (
		error instanceof ApiError &&
		error.statusCode === 409 &&
		(error.apiProblemDetails as unknown as Record<string, unknown> | undefined)?.["outcome"] === "Busy"
	);
}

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

type ConfirmAction = "remove" | "forceStop";

/** One card per runtime the node knows: setup state, prerequisites, install progress, and a managed runtime's server. */
export function RuntimeCards() {
	const { t } = useTranslation();
	const runtimes = useRuntimes();
	if (runtimes.isPending) {
		return (
			<Group gap="sm" role="status" aria-live="polite">
				<Loader size="sm" />
				<Text c="dimmed">{t(`${prefix}.loading`)}</Text>
			</Group>
		);
	}
	if (runtimes.isError) {
		return <InlineErrorAlert message={apiErrorMessage(runtimes.error, t(`${prefix}.loadError`))} />;
	}
	return runtimes.data.runtimes.map((runtime) => <RuntimeCard key={runtime.runtimeId} runtime={runtime} />);
}

function RuntimeCard({ runtime }: { readonly runtime: Runtime }) {
	const { t } = useTranslation();
	const action = useRuntimeAction();
	// The action survives the dialog closing, so the title does not flip mid close-animation.
	const [confirmAction, setConfirmAction] = useState<ConfirmAction>("remove");
	const [confirmOpen, setConfirmOpen] = useState(false);
	const { setup, runtimeId, displayName } = runtime;
	const server = setup?.server ?? undefined;
	const startingSeconds = useStartingSeconds(server?.startedAtUtc, server?.phase === "Starting");

	const label = (group: string, set: ReadonlySet<string> | Readonly<Record<string, string>>, value: string): string =>
		known(set, value) ? t(`${prefix}.${group}.${value}`) : value;
	const run = (name: RuntimeManagementAction, force?: boolean): void =>
		action.mutate(
			{ path: { runtimeId, action: name }, query: force === undefined ? undefined : { force } },
			{
				onError: (error) => {
					if (name === "stop" && !force && isBusyRefusal(error)) {
						openConfirm("forceStop");
						return;
					}
					toast.error(apiErrorMessage(error, t(`${prefix}.actionError`, { runtime: displayName })));
				},
			},
		);
	const pending = (name: RuntimeManagementAction): boolean => action.isPending && action.variables?.path.action === name;
	const openConfirm = (next: ConfirmAction): void => {
		setConfirmAction(next);
		setConfirmOpen(true);
	};
	const confirm = (): void => {
		setConfirmOpen(false);
		if (confirmAction === "remove") {
			run("remove");
		} else {
			run("stop", true);
		}
	};

	const renderPrerequisites = (current: RuntimeSetup) =>
		current.prerequisites.length === 0 ? null : (
			<Stack gap={4}>
				<Text fw={500} size="sm">
					{t(`${prefix}.prerequisitesTitle`)}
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

	const renderSetup = (current: RuntimeSetup) => {
		const installing = current.install.isRunning || current.state === "Installing";
		const busy = installing || current.state === "Removing" || action.isPending;
		const installed = current.installedVersion != null;
		const components = current.installedComponents.map((component) => `${component.name} ${component.version}`);
		return (
			<Stack gap="sm" data-testid={`runtime-setup-${runtimeId}`}>
				{installed ? (
					<Text size="sm" data-testid={`runtime-installed-${runtimeId}`}>
						{[current.installedVersion, current.variant, ...components].filter(Boolean).join(" · ")}
					</Text>
				) : null}
				{current.mismatches.length > 0 ? (
					<Alert color="yellow" title={t(`${prefix}.mismatches`)}>
						<List size="sm">
							{current.mismatches.map((mismatch) => (
								<List.Item key={mismatch}>{mismatch}</List.Item>
							))}
						</List>
					</Alert>
				) : null}
				{renderPrerequisites(current)}
				{runtime.canManage && !installed ? (
					<Text size="sm">
						{t(runtimeId === STRATA_RUNTIME_ID ? `${prefix}.strataFootprint` : `${prefix}.diskFootprint`, {
							footprint: current.diskFootprint,
						})}
					</Text>
				) : null}
				{installing ? (
					<Group gap="xs">
						<Loader size="xs" />
						<Text size="sm" role="status" data-testid={`runtime-install-phase-${runtimeId}`}>
							{label("phases", knownPhases, current.install.phase)}
						</Text>
					</Group>
				) : null}
				{current.install.sanitizedError ? (
					<InlineErrorAlert title={t(`${prefix}.installFailed`)} message={current.install.sanitizedError} />
				) : null}
				{current.install.logLines.length > 0 ? (
					<ScrollArea.Autosize mah={220} type="auto">
						<Code block={true}>{current.install.logLines.join("\n")}</Code>
					</ScrollArea.Autosize>
				) : null}
				{runtime.canManage ? (
					<Group gap="sm">
						{installing ? (
							<Button variant="light" loading={pending("cancel")} onClick={() => run("cancel")}>
								{t(`${prefix}.cancel`)}
							</Button>
						) : null}
						{!installing && installableStates.has(current.state) ? (
							<Button
								leftSection={<IconDownload size={16} />}
								// A repair may only rename the parked runtime back, which needs no install headroom; the server refuses otherwise.
								disabled={busy || (!current.canInstall && current.state !== "RepairRequired")}
								loading={pending("install")}
								onClick={() => run("install")}
							>
								{t(`${prefix}.${current.state.startsWith("Update") ? "update" : "install"}`)}
							</Button>
						) : null}
						{installed && !installing ? (
							<Button
								color="red"
								variant="light"
								leftSection={<IconTrash size={16} />}
								disabled={busy}
								loading={pending("remove")}
								onClick={() => openConfirm("remove")}
							>
								{t(`${prefix}.remove`)}
							</Button>
						) : null}
					</Group>
				) : null}
			</Stack>
		);
	};

	const renderServer = (state: RuntimeServer) => {
		const model = state.modelDisplayName ?? withoutRuntimeScheme(state.routingModelId ?? "");
		const detail =
			state.phase === "Starting"
				? t(`${prefix}.server.starting`, { model, seconds: startingSeconds })
				: state.phase === "Ready"
					? t(`${prefix}.server.running`, { model, count: state.leases })
					: null;
		return (
			<Stack gap="xs" data-testid={`runtime-server-${runtimeId}`}>
				<Group gap="sm">
					<Title order={3} size="h5">
						{t(`${prefix}.server.title`)}
					</Title>
					<Badge
						role="status"
						variant="dot"
						color={known(serverPhaseColors, state.phase) ? serverPhaseColors[state.phase] : "gray"}
					>
						{label("server.phases", serverPhaseColors, state.phase)}
					</Badge>
				</Group>
				{detail ? <Text size="sm">{detail}</Text> : null}
				{state.lastFailure ? <InlineErrorAlert title={t(`${prefix}.server.lastFailure`)} message={state.lastFailure} /> : null}
				{state.lastFailureTail ? (
					<details>
						<summary>
							<Text span={true} size="sm">
								{t(`${prefix}.server.tail`)}
							</Text>
						</summary>
						<ScrollArea.Autosize mah={220} type="auto">
							<Code block={true}>{state.lastFailureTail}</Code>
						</ScrollArea.Autosize>
					</details>
				) : null}
				{runtime.canManage && stoppablePhases.has(state.phase) ? (
					<Group>
						<Button
							color="red"
							variant="light"
							leftSection={<IconPlayerStop size={16} />}
							loading={pending("stop")}
							onClick={() => (state.leases > 0 ? openConfirm("forceStop") : run("stop", false))}
						>
							{t(`${prefix}.server.stop`)}
						</Button>
					</Group>
				) : null}
			</Stack>
		);
	};

	const confirmKey = confirmAction === "remove" ? "removeConfirm" : "server.forceStopConfirm";
	return (
		<Card withBorder={true} radius="md" p="lg" data-testid={`runtime-card-${runtimeId}`}>
			<Stack gap="md">
				<Group gap="sm">
					<Title order={2} size="h4">
						{displayName}
					</Title>
					{setup ? (
						<Badge
							variant="dot"
							color={known(stateColors, setup.state) ? stateColors[setup.state] : "gray"}
							data-testid={`runtime-state-${runtimeId}`}
						>
							{label("states", stateColors, setup.state)}
						</Badge>
					) : null}
				</Group>
				{knownDescriptions.has(runtimeId) ? (
					<Text size="sm" c="dimmed">
						{t(`${prefix}.descriptions.${runtimeId}`)}
					</Text>
				) : null}
				{setup && !setup.supported ? (
					<Alert color="gray" title={t(`${prefix}.unsupportedTitle`)} data-testid={`runtime-unsupported-${runtimeId}`}>
						{setup.reason}
					</Alert>
				) : null}
				{setup?.supported && setup.reason ? (
					<Text size="sm" c="dimmed">
						{setup.reason}
					</Text>
				) : null}
				{setup && !setup.supported && !setup.installedVersion ? renderPrerequisites(setup) : null}
				{setup && (setup.supported || setup.installedVersion) ? renderSetup(setup) : null}
				{server && (setup?.supported || server.phase !== "Stopped") ? renderServer(server) : null}
				<RuntimeVersionsButton runtimes={[runtime]} />
				{runtime.canManage ? (
					<Text size="sm" c="dimmed">
						{runtimeId === STRATA_RUNTIME_ID ? t(`${prefix}.strataNote`) : t(`${prefix}.modelsNote`)}
					</Text>
				) : null}
			</Stack>

			<DialogShell
				opened={confirmOpen}
				onClose={() => setConfirmOpen(false)}
				title={t(`${prefix}.${confirmKey}Title`, { runtime: displayName })}
				size="sm"
				enableFullScreenToggle={false}
				data-testid={`runtime-confirm-${runtimeId}`}
				footer={
					<>
						<Button variant="default" onClick={() => setConfirmOpen(false)}>
							{t("common.cancel")}
						</Button>
						<Button color="red" onClick={confirm}>
							{t(`${prefix}.${confirmKey}`)}
						</Button>
					</>
				}
			>
				<Text size="sm">{t(`${prefix}.${confirmKey}Body`, { runtime: displayName })}</Text>
			</DialogShell>
		</Card>
	);
}
