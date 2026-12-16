import { Alert, Button, Card, Group, Loader, Stack, Tabs, Text, Title } from "@mantine/core";
import { IconPlayerPause, IconPlayerPlay } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { isTransientError } from "@/core/api/errors/RetryClassification";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { SwarmActions } from "@/features/swarms/components/SwarmActions";
import { SwarmBoard } from "@/features/swarms/components/SwarmBoard";
import { SwarmConnections } from "@/features/swarms/components/SwarmConnections";
import { SwarmEvents } from "@/features/swarms/components/SwarmEvents";
import { SwarmFiles } from "@/features/swarms/components/SwarmFiles";
import { SwarmMailbox } from "@/features/swarms/components/SwarmMailbox";
import { SwarmMembers } from "@/features/swarms/components/SwarmMembers";
import { SwarmResources } from "@/features/swarms/components/SwarmResources";
import { SwarmStatus } from "@/features/swarms/components/SwarmStatus";
import { useSwarmHub, visibleAnswer } from "@/features/swarms/hooks/useSwarmHub";
import { nextCommand, type SendCommand } from "@/features/swarms/models/SwarmModels";
import { useSwarm, useSwarmCommand } from "@/features/swarms/queries/useSwarms";

export function SwarmWorkspace({ workspaceId }: { workspaceId: string }) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const hub = useSwarmHub(workspaceId);
	const workspace = useSwarm(workspaceId, hub.connected, hub.version);
	const command = useSwarmCommand(workspaceId);
	if (workspace.isPending) {
		return <Loader aria-label={t("pages.swarms.loading")} />;
	}
	if (workspace.isError) {
		return (
			<InlineErrorAlert message={apiErrorMessage(workspace.error, t("pages.swarms.loadFailed"))}>
				<Button variant="light" onClick={() => workspace.refetch().catch(() => undefined)}>
					{t("pages.swarms.retry")}
				</Button>
			</InlineErrorAlert>
		);
	}
	const { state, version } = workspace.data;
	const detail = workspace.data;
	const answers = Object.values(hub.frames)
		.map((frame) => visibleAnswer(frame, detail))
		.filter((answer) => answer !== undefined);
	const status = state.status ?? "Unknown";
	const active = status === "Running" || status === "Pausing" || status === "Waiting";
	const done = status === "Completed" || status === "Cancelled";
	const busy = command.isPending || version < hub.version;
	const send: SendCommand = (action, onSuccess) => {
		const retry = command.isError && isTransientError(command.error) ? command.variables.body.command : undefined;
		command.mutate({ path: { workspaceId }, body: { command: nextCommand(action, version, retry) } }, { onSuccess });
	};
	const actions =
		(detail.toolOffers?.length ?? 0) > 0 || (detail.providerTargets?.length ?? 0) > 0 || (state.effects?.length ?? 0) > 0;
	const cancel = async () => {
		if (
			await confirm({
				title: t("pages.swarms.cancelTitle"),
				description: t("pages.swarms.cancelHint"),
				confirmationText: t("pages.swarms.cancel"),
				cancellationText: t("pages.swarms.keep"),
			})
		) {
			send({ action: "Cancel" });
		}
	};
	return (
		<Stack style={{ overflowWrap: "anywhere" }}>
			<Card withBorder={true}>
				<Stack gap="sm">
					<Group justify="space-between">
						<Group>
							<Title order={2} size="h3">
								{state.title}
							</Title>
							<span role="status">
								<SwarmStatus status={status} />
							</span>
						</Group>
						<Group gap="xs">
							{["Paused", "Blocked", "Interrupted", "Expired"].includes(status) && (
								<Button disabled={busy} leftSection={<IconPlayerPlay size={16} />} onClick={() => send({ action: "Resume" })}>
									{state.attempts ? t("pages.swarms.resume") : t("pages.swarms.start")}
								</Button>
							)}
							{(status === "Running" || status === "Waiting") && (
								<Button disabled={busy} leftSection={<IconPlayerPause size={16} />} onClick={() => send({ action: "Pause" })}>
									{t("pages.swarms.pause")}
								</Button>
							)}
							{!done && (
								<Button variant="light" disabled={busy} color="red" onClick={cancel}>
									{t("pages.swarms.cancel")}
								</Button>
							)}
						</Group>
					</Group>
					<Text size="sm" style={{ whiteSpace: "pre-wrap" }}>
						{state.assignment}
					</Text>
					<Group gap="md">
						<Text c="dimmed" size="sm">
							{withoutRuntimeScheme(state.model)}
						</Text>
						<Text c="dimmed" size="sm">
							{t("pages.swarms.progress", {
								finished: state.tasks.filter((task) => task.result).length,
								total: state.tasks.length,
								attempts: state.attempts ?? 0,
							})}
						</Text>
						<Text c={hub.connected ? "teal" : "dimmed"} size="sm">
							{hub.connected ? t("pages.swarms.live") : t("pages.swarms.fallback")}
						</Text>
					</Group>
					{state.reason && <Alert color="orange">{t(`pages.swarms.reason.${state.reason}`, state.reason)}</Alert>}
					{status === "Pausing" && <Text size="sm">{t("pages.swarms.pausing")}</Text>}
				</Stack>
			</Card>
			<SwarmResources
				detail={detail}
				activePreviews={answers.filter((item) => item.slot != null && item.slot >= 2).length}
				capacity={answers.find((answer) => answer.capacity != null)?.capacity}
			/>
			{command.isError && <InlineErrorAlert message={apiErrorMessage(command.error, t("pages.swarms.commandFailed"))} />}
			<Tabs defaultValue="board" keepMounted={false}>
				<Tabs.List mb="md">
					<Tabs.Tab value="board">{t("pages.swarms.board")}</Tabs.Tab>
					{detail.canManageMembers && (
						<Tabs.Tab value="members">{t("pages.swarms.roster", { size: state.participants.length })}</Tabs.Tab>
					)}
					<Tabs.Tab value="mailbox">{t("pages.swarms.mailbox")}</Tabs.Tab>
					<Tabs.Tab value="connections">{t("pages.swarms.network.title")}</Tabs.Tab>
					{actions && <Tabs.Tab value="actions">{t("pages.swarms.effects.title")}</Tabs.Tab>}
					<Tabs.Tab value="files">{t("pages.swarms.files.title")}</Tabs.Tab>
					<Tabs.Tab value="timeline">{t("pages.swarms.timeline")}</Tabs.Tab>
				</Tabs.List>
				<Tabs.Panel value="board">
					<Text size="sm" c="dimmed" mb="sm">
						{t(detail.summaryTargets?.length ? "pages.swarms.summary.available" : "pages.swarms.summary.unsupported")}
					</Text>
					<SwarmBoard workspaceId={workspaceId} state={state} answers={answers} restricted={detail.restrictedRevisions ?? []} />
				</Tabs.Panel>
				{detail.canManageMembers && (
					<Tabs.Panel value="members">
						<SwarmMembers detail={detail} busy={busy} active={active} send={send} />
					</Tabs.Panel>
				)}
				<Tabs.Panel value="mailbox">
					<SwarmMailbox restricted={detail.restrictedRevisions ?? []} state={state} active={active} busy={busy} send={send} />
				</Tabs.Panel>
				<Tabs.Panel value="connections">
					<SwarmConnections detail={detail} />
				</Tabs.Panel>
				{actions && (
					<Tabs.Panel value="actions">
						<SwarmActions detail={detail} busy={busy} active={active} send={send} />
					</Tabs.Panel>
				)}
				<Tabs.Panel value="files">
					<SwarmFiles detail={detail} busy={busy} send={send} />
				</Tabs.Panel>
				<Tabs.Panel value="timeline">
					<SwarmEvents state={state} version={version} workspaceId={workspaceId} />
				</Tabs.Panel>
			</Tabs>
		</Stack>
	);
}
