import { Badge, Button, Checkbox, FileButton, Group, Loader, Paper, SegmentedControl, Stack, Text } from "@mantine/core";
import { IconHistory, IconRefresh, IconVersions } from "@tabler/icons-react";
import { useRef, useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type {
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeVersionChoiceResponse as Choice,
} from "@/core/api/generated";
import { formatBytes } from "@/core/formatting/BytesFormatting";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { STRATA_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { useRefreshLlamaCppRuntime } from "@/core/runtimes/queries/useRefreshLlamaCppRuntime";
import { useRuntimeAction } from "@/core/runtimes/queries/useRuntimeAction";
import { useRuntimeVersions } from "@/core/runtimes/queries/useRuntimeVersions";
import { DialogShell } from "@/core/ui/components/DialogShell/DialogShell";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { useConfirm } from "@/core/ui/hooks/useConfirm";

const prefix = "pages.nodeSettings.runtimeVersions";

export function RuntimeVersionsButton({ runtimes }: { readonly runtimes: readonly Runtime[] }) {
	const { t } = useTranslation();
	const [opened, setOpened] = useState(false);
	const [request, setRequest] = useState<AbortController | null>(null);
	const [runtimeId, setRuntimeId] = useState<string>();
	const available = runtimes.filter((item) => item.hasVersions);
	const runtime = available.find((item) => item.runtimeId === runtimeId) ?? available[0];
	if (!runtime) {
		return null;
	}
	const label = available.length > 1 ? t(`${prefix}.open`) : t(`${prefix}.manage`, { runtime: runtime.displayName });
	return (
		<>
			<Button variant="default" leftSection={<IconVersions size={16} aria-hidden="true" />} onClick={() => setOpened(true)}>
				{label}
			</Button>
			<DialogShell
				opened={opened}
				onClose={() => setOpened(false)}
				title={label}
				size="lg"
				showCloseButton={!request}
				closeOnClickOutside={!request}
				closeOnEscape={!request}
			>
				<Stack gap="md">
					{available.length > 1 ? (
						<SegmentedControl
							aria-label={label}
							fullWidth={true}
							value={runtime.runtimeId}
							onChange={setRuntimeId}
							disabled={!!request}
							data={available.map((item) => ({ value: item.runtimeId, label: item.displayName }))}
						/>
					) : null}
					{opened ? <VersionPanel key={runtime.runtimeId} runtime={runtime} request={request} setRequest={setRequest} /> : null}
				</Stack>
			</DialogShell>
		</>
	);
}

function VersionPanel({
	runtime,
	request,
	setRequest,
}: {
	readonly runtime: Runtime;
	readonly request: AbortController | null;
	readonly setRequest: (controller: AbortController | null) => void;
}) {
	const { runtimeId, setup } = runtime;
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const { versions, selection, catalog } = useRuntimeVersions(runtimeId);
	const refreshReleases = useRefreshLlamaCppRuntime();
	const action = useRuntimeAction();
	const resetFile = useRef<() => void>(null);
	const summary = useRef<HTMLParagraphElement>(null);
	const restoreFocus = () => {
		// Activation can remove or disable the button that opened the confirmation.
		if (!document.activeElement || document.activeElement === document.body) {
			summary.current?.focus();
		}
	};
	const [localOnly, setLocalOnly] = useState(false);
	const [checking, setChecking] = useState(false);
	const [notice, setNotice] = useState<string>();
	const [error, setError] = useState<string>();
	const data = versions.data;
	if (!data) {
		return versions.isError ? (
			<InlineErrorAlert message={apiErrorMessage(versions.error, t(`${prefix}.loadError`))} />
		) : (
			<Loader size="sm" role="status" aria-label={t("pages.nodeSettings.runtimeCards.loading")} />
		);
	}
	const installing = setup?.install.isRunning === true;
	const running = setup?.server != null && setup.server.phase !== "Stopped";
	const busy = !!request || installing;
	const inUse = (setup?.server?.leases ?? 0) > 0;
	const stable = data.latestStable;
	const choices = data.choices;
	const source = (choice: Choice) => {
		if (choice.source === "XE signed") {
			return t(`${prefix}.sourceSigned`);
		}
		if (choice.source === "Source") {
			return t(`${prefix}.sourceBuild`);
		}
		return choice.source;
	};
	const refresh = async () => {
		setChecking(true);
		setError(undefined);
		try {
			if (runtimeId === "llamacpp") {
				await refreshReleases();
			} else {
				await versions.refetch({ throwOnError: true });
			}
		} catch (e) {
			setError(apiErrorMessage(e, t(`${prefix}.loadError`)));
		} finally {
			setChecking(false);
		}
	};
	const select = async (choice: Choice, title: string) => {
		const allowDownload = !choice.installationVerified && !localOnly;
		const description = allowDownload
			? t(`${prefix}.downloadConfirm`, {
					source: source(choice),
					version: choice.version,
					size: choice.downloadBytes ? formatBytes(choice.downloadBytes) : t(`${prefix}.downloadUnknown`),
				})
			: t(`${prefix}.confirm`, { version: choice.version });
		if (
			!(await confirm({
				title,
				description,
				onClosed: restoreFocus,
				confirmationText: title,
				cancellationText: t("common.cancel"),
			}))
		) {
			return;
		}
		setError(undefined);
		setNotice(undefined);
		const controller = new AbortController();
		setRequest(controller);
		try {
			const result = await selection.mutateAsync({
				path: { runtimeId },
				signal: controller.signal,
				body: {
					versionId: choice.id,
					expectedGeneration: data.generation,
					allowDownload,
				},
			});
			if (result.activeId === choice.id && result.generation !== data.generation) {
				setNotice(t(`${prefix}.selected`, { version: choice.version }));
			}
		} catch (e) {
			if (controller.signal.aborted) {
				setNotice(t(`${prefix}.cancelRequested`));
			} else {
				setError(apiErrorMessage(e, t(`${prefix}.selectError`)));
			}
		} finally {
			setRequest(null);
		}
	};
	const importFile = async (file: File | null) => {
		resetFile.current?.();
		if (!file) {
			return;
		}
		setError(undefined);
		setNotice(undefined);
		if (file.size === 0 || file.size > 2 * 1024 * 1024) {
			setError(t(`${prefix}.invalidFile`));
			return;
		}
		if (
			!(await confirm({
				onClosed: restoreFocus,
				title: t(`${prefix}.import`),
				description: t(`${prefix}.confirmImport`, { file: file.name }),
				confirmationText: t(`${prefix}.import`),
				cancellationText: t("common.cancel"),
			}))
		) {
			return;
		}
		const controller = new AbortController();
		setRequest(controller);
		try {
			await catalog.mutateAsync({ path: { runtimeId }, signal: controller.signal, body: { document: await file.text() } });
			setNotice(t(`${prefix}.imported`));
		} catch (e) {
			if (controller.signal.aborted) {
				setNotice(t(`${prefix}.waitStopped`));
			} else {
				setError(apiErrorMessage(e, t(`${prefix}.importError`)));
			}
		} finally {
			catalog.reset();
			setRequest(null);
		}
	};
	const runAction = (name: "stop" | "cancel") => {
		setError(undefined);
		setNotice(undefined);
		const controller = new AbortController();
		setRequest(controller);
		action.mutate(
			{ path: { runtimeId, action: name }, signal: controller.signal },
			{
				onError: (e) =>
					controller.signal.aborted
						? setNotice(t(`${prefix}.waitStopped`))
						: setError(apiErrorMessage(e, t(`${prefix}.selectError`))),
				onSettled: () => setRequest(null),
			},
		);
	};

	const pending = stable && !choices.some((choice) => choice.version.split(" ", 1)[0] === stable);
	const installError = setup?.install.sanitizedError;
	return (
		<Stack gap="sm" style={{ overflowWrap: "anywhere" }}>
			<Text size="sm" ref={summary} tabIndex={-1}>
				{t(`${prefix}.shared`)}
			</Text>
			{runtimeId === STRATA_RUNTIME_ID ? <Text size="sm">{t(`${prefix}.strataProof`)}</Text> : null}
			{runtimeId === "vllm" ? <Text size="sm">{t(`${prefix}.proof`)}</Text> : null}
			<Group justify="space-between">
				<Stack gap={2}>
					<Text fw={500} size="sm">
						{t(`${prefix}.stable`)} · {stable ?? t(`${prefix}.unknown`)}
					</Text>
					{pending ? (
						<Badge variant="dot" color="yellow">
							{t(`${prefix}.pending`)}
						</Badge>
					) : null}
					{data.observedAtUtc ? (
						<Text c="dimmed" size="xs">
							{t(`${prefix}.observed`, { date: formatTimestamp(data.observedAtUtc) })}
						</Text>
					) : null}
				</Stack>
				<Button
					variant="subtle"
					size="xs"
					onClick={refresh}
					leftSection={<IconRefresh size={16} aria-hidden="true" />}
					loading={checking}
					disabled={busy}
				>
					{runtimeId === "llamacpp" ? t(`${prefix}.check`) : t(`${prefix}.refresh`)}
				</Button>
			</Group>
			{data.notice ? (
				<Text size="sm" role="alert">
					{data.notice}
				</Text>
			) : null}
			{running ? (
				<Group>
					<Text size="sm">{t(inUse ? `${prefix}.inUse` : `${prefix}.stopping`)}</Text>
					{runtime.canManage ? (
						<Button size="xs" variant="default" onClick={() => runAction("stop")} disabled={!!request || inUse}>
							{t("pages.nodeSettings.runtimeCards.server.stop")}
						</Button>
					) : null}
				</Group>
			) : null}
			{installing && !selection.isPending ? (
				<Group>
					<Loader size="xs" />
					<Text size="sm" role="status">
						{setup.install.logLines.at(-1) ?? t(`${prefix}.updating`)}
					</Text>
					<Button disabled={!!request} size="xs" variant="default" onClick={() => runAction("cancel")}>
						{t(`${prefix}.cancel`)}
					</Button>
				</Group>
			) : selection.isPending ? (
				<Group>
					<Loader size="xs" />
					<Text size="sm" role="status">
						{t(`${prefix}.updating`)}
					</Text>
					<Button size="xs" onClick={() => request?.abort()} variant="default">
						{t(`${prefix}.cancelSelection`)}
					</Button>
				</Group>
			) : null}
			{request && !selection.isPending ? (
				<Button size="xs" onClick={() => request.abort()} variant="default">
					{t(`${prefix}.stopWaiting`)}
				</Button>
			) : null}
			{notice ? (
				<Text role="status" size="sm">
					{notice}
				</Text>
			) : null}
			{error || versions.isError ? <InlineErrorAlert message={error ?? t(`${prefix}.loadError`)} /> : null}
			{!busy && installError ? <InlineErrorAlert message={installError} /> : null}
			<Checkbox
				checked={localOnly}
				onChange={(event) => setLocalOnly(event.currentTarget.checked)}
				disabled={busy}
				label={t(`${prefix}.offline`)}
				description={t(`${prefix}.offlineHint`)}
			/>
			{choices.map((choice) => {
				const active = data.activeId === choice.id;
				const previous = data.previousId === choice.id;
				const repair = choice.installed && !choice.installationVerified;
				const title = t(
					repair
						? `${prefix}.repairVersion`
						: previous
							? `${prefix}.rollbackVersion`
							: choice.installationVerified
								? `${prefix}.activateVersion`
								: `${prefix}.installVersion`,
					{ version: choice.version },
				);
				const actionText =
					previous && !repair
						? t(`${prefix}.rollback`)
						: choice.installationVerified
							? t(`${prefix}.select`)
							: choice.installed
								? t(`${prefix}.repair`)
								: t(`${prefix}.install`);
				return (
					<Paper key={choice.id} withBorder={true} p="sm">
						<Stack gap="xs">
							<Group justify="space-between">
								<Text fw={600}>{choice.version}</Text>
								<Group gap="xs">
									{active ? (
										<Badge variant="dot" color="green">
											{t(`${prefix}.active`)}
										</Badge>
									) : null}
									{previous ? (
										<Badge variant="dot" color="gray">
											{t(`${prefix}.previous`)}
										</Badge>
									) : null}
									{data.recommendedId === choice.id ? <Badge variant="dot">{t(`${prefix}.recommended`)}</Badge> : null}
								</Group>
							</Group>
							<Text size="sm">
								{source(choice)} ·{" "}
								{choice.installationVerified
									? t(`${prefix}.verified`)
									: choice.installed
										? t(`${prefix}.legacy`)
										: t(`${prefix}.available`)}
							</Text>
							<Group gap="sm">
								{choice.installedBytes ? (
									<Text size="xs" c="dimmed">
										{t(`${prefix}.disk`, { size: formatBytes(choice.installedBytes) })}
									</Text>
								) : null}
								{choice.downloadBytes ? (
									<Text size="xs" c="dimmed">
										{t(`${prefix}.download`, { size: formatBytes(choice.downloadBytes) })}
									</Text>
								) : null}
								{choice.requiredFreeBytes ? (
									<Text size="xs" c="dimmed">
										{t(`${prefix}.free`, { size: formatBytes(choice.requiredFreeBytes) })}
									</Text>
								) : null}
							</Group>
							<details>
								<summary aria-label={`${t(`${prefix}.details`)} · ${choice.version}`}>{t(`${prefix}.details`)}</summary>
								{choice.components.map((component) => (
									<Text size="sm" key={component.name}>
										{component.name} · {component.version}
									</Text>
								))}
								<Text size="xs" c="dimmed">
									{t(`${prefix}.identifier`)} · {choice.id}
								</Text>
							</details>
							{choice.blockedReason ? (
								<Text size="sm" c="dimmed">
									{choice.blockedReason}
								</Text>
							) : null}
							{!active || !choice.installationVerified ? (
								<Group justify="end">
									<Button
										variant="default"
										size="xs"
										aria-label={title}
										leftSection={previous ? <IconHistory size={16} aria-hidden="true" /> : null}
										disabled={busy || running || !!choice.blockedReason || versions.isError}
										onClick={() => select(choice, title)}
									>
										{actionText}
									</Button>
								</Group>
							) : null}
						</Stack>
					</Paper>
				);
			})}
			{data.retainedBytes > 0 ? (
				<Text size="sm">{t(`${prefix}.retained`, { size: formatBytes(data.retainedBytes) })}</Text>
			) : null}
			{data.canImport ? (
				<>
					<FileButton resetRef={resetFile} onChange={importFile} accept="application/json,.json">
						{(props) => (
							<Button {...props} variant="default" disabled={busy} loading={catalog.isPending}>
								{t(`${prefix}.import`)}
							</Button>
						)}
					</FileButton>
					<Text size="xs" c="dimmed">
						{t(`${prefix}.importHint`)}
					</Text>
				</>
			) : (runtimeId === "vllm" || runtimeId === STRATA_RUNTIME_ID) && !data.notice ? (
				<Text size="sm" c="dimmed">
					{t(`${prefix}.noKey`)}
				</Text>
			) : null}
		</Stack>
	);
}
