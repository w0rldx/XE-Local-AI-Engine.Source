import { Button, Card, Code, Group, Loader, SimpleGrid, Stack, Text, Title } from "@mantine/core";
import { IconFileText } from "@tabler/icons-react";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { saveBlob } from "@/core/api/utils/DownloadBlob";
import { formatBytes } from "@/core/formatting/BytesFormatting";
import { formatDurationSeconds, formatTimestamp } from "@/core/formatting/TimeFormatting";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";
import { DialogShell } from "@/core/ui/components/DialogShell/DialogShell";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { SwarmStatus } from "@/features/swarms/components/SwarmStatus";
import { allTasks, labelOf, type SendCommand, type SwarmState, type SwarmTask } from "@/features/swarms/models/SwarmModels";
import { useSwarmArtifact } from "@/features/swarms/queries/useSwarms";

interface BoardProps {
	workspaceId: string;
	state: SwarmState;
	current?: boolean;
	archive?: { send: SendCommand; busy: boolean };
	restricted?: string[];
	labels?: Record<string, string>;
	answers?: { taskId: string; text: string; slot?: number | null }[];
}

export function SwarmBoard({ workspaceId, state, answers, labels, current = true, archive, restricted = [] }: BoardProps) {
	const { t } = useTranslation();
	const [selected, setSelected] = useState<string>();
	const inspected = state.tasks.find(
		(task) => current && task.id === selected && task.result && !task.result.deleted && !restricted.includes(task.result.id),
	);
	return (
		<SimpleGrid cols={{ base: 1, sm: 2, lg: 3 }}>
			{state.tasks.map((task, index) => {
				const answer = answers?.find((item) => item.taskId === task.id);
				const member = state.participants.find((item) => item.id === task.participantId);
				const inputs = task.inputTaskIds.map((id) => {
					const source = allTasks(state).find((item) => item.id === id);
					if (!source) {
						return null;
					}
					const author = labelOf(state, source.participantId) ?? labels?.[source.participantId];
					return source.result ? t("pages.swarms.version", { author, number: source.result.number }) : author;
				});
				const effort = member?.reasoningEffort;
				return (
					<Card withBorder={true} key={task.id} miw={0} style={{ overflowWrap: "anywhere" }}>
						<Stack gap="sm" h="100%">
							<Group justify="space-between">
								<Text tt="uppercase" c="dimmed" size="xs" fw={600}>
									{t("pages.swarms.task", { number: index + 1 })}
								</Text>
								<SwarmStatus status={task.status} />
							</Group>
							<Title order={3} size="h4">
								{member?.label ?? labels?.[task.participantId]}
							</Title>
							<Text size="sm" style={{ whiteSpace: "pre-wrap" }}>
								{task.instruction}
							</Text>
							{member && (
								<Text size="xs" c="dimmed">
									{withoutRuntimeScheme(member.model ?? state.model)} ·{" "}
									{t("pages.swarms.binding", {
										number: member.definitionVersion,
										effort: !effort
											? t("pages.swarms.inherit")
											: effort === "on"
												? t("pages.swarms.on")
												: t(`pages.agents.form.reasoningEffort.options.${effort}`, effort),
									})}
								</Text>
							)}
							{inputs.length > 0 && (
								<Text size="sm" c="dimmed">
									{t("pages.swarms.dependencies", { sources: inputs.join(", ") })}
								</Text>
							)}
							{task.step && (
								<Text size="sm" c="blue">
									{t(`pages.swarms.documents.step.${task.step}`)}
								</Text>
							)}
							{task.coverage?.map((item, sourceIndex) => (
								<Text key={item.sourceId} size="sm" c={item.partial ? "orange" : "dimmed"}>
									{t("pages.swarms.documents.progress", {
										marker: sourceIndex + 1,
										name: state.session?.sources?.find((source) => source.id === item.sourceId)?.name ?? item.sourceId,
										start: item.start,
										through: item.through ?? item.start,
										total: item.total,
										calls: item.calls ?? 0,
										mode: t(`pages.swarms.documents.modeName.${item.mode}`),
									})}
									{item.partial && t("pages.swarms.documents.limited")}
									{task.result && item.cited && t("pages.swarms.documents.cited")}
								</Text>
							))}
							{task.status === "Queued" && <Text size="sm">{t("pages.swarms.waitPermit")}</Text>}
							{task.status === "Blocked" && <Text size="sm">{t("pages.swarms.reason.NoReadyTask")}</Text>}
							{answer?.slot != null && <Text size="xs">{t("pages.swarms.slot", { number: answer.slot })}</Text>}
							{answer && (
								<Text
									component="div"
									size="sm"
									p="sm"
									bg="var(--mantine-color-default-hover)"
									mah={240}
									aria-live="off"
									style={{ whiteSpace: "pre-wrap", overflowY: "auto" }}
								>
									{answer.text}
								</Text>
							)}
							{task.startedAtUtc != null && task.queuedAtUtc != null && (
								<Text size="xs" c="dimmed">
									{t("pages.swarms.latency", {
										queue: formatDurationSeconds(task.timing?.permitWaitMs ?? task.startedAtUtc - task.queuedAtUtc),
										first: formatDurationSeconds(task.firstFragmentMs ?? null),
									})}
								</Text>
							)}
							{task.budget && (
								<Text size="xs">
									{t("pages.swarms.budget.requested", {
										window: task.budget.contextTokens ?? t("pages.swarms.budget.model"),
										limit: task.budget.maxOutputTokens,
										seconds: task.budget.timeoutSeconds,
									})}
								</Text>
							)}
							{task.timing?.contextTokens != null && (
								<Text size="xs" c="dimmed">
									{t("pages.swarms.budget.actual", {
										window: task.timing.contextTokens,
										reserved: task.timing.reservedTokens,
										output: task.outputTokens ?? "—",
										limit: task.budget?.maxOutputTokens ?? 2048,
										seconds: task.timing.timeoutSeconds,
									})}
								</Text>
							)}
							{task.timing && (
								<Text size="xs" c="dimmed">
									{t("pages.swarms.timings", {
										access: t(`pages.swarms.access.${task.timing.admission}`, task.timing.admission ?? ""),
										slot: task.timing.slot ?? "—",
										ready: formatDurationSeconds(task.timing.modelReadyMs ?? null),
										reasoning: formatDurationSeconds(task.timing.firstReasoningMs ?? null),
										total: formatDurationSeconds(task.timing.elapsedMs ?? null),
										rate: task.timing.tokensPerSecond?.toFixed(1) ?? "—",
									})}
								</Text>
							)}
							{task.result?.deleted && <Text size="sm">{t("pages.swarms.files.removed")}</Text>}
							{task.result && !task.result.deleted && restricted.includes(task.result.id) && (
								<Text size="sm">{t("pages.swarms.files.restricted")}</Text>
							)}
							{task.result && !task.result.deleted && !restricted.includes(task.result.id) && (
								<>
									<Text size="xs" c="dimmed">
										{t("pages.swarms.usage", {
											input: task.inputTokens ?? "—",
											output: task.outputTokens ?? "—",
											size: formatBytes(task.result.sizeBytes),
										})}
									</Text>
									<Button
										mt="auto"
										disabled={!current}
										variant="light"
										leftSection={<IconFileText size={16} />}
										onClick={() => setSelected(task.id)}
										aria-label={`${t("pages.swarms.read", { number: task.result.number })} · ${member?.label ?? labels?.[task.participantId]}`}
									>
										{t("pages.swarms.read", { number: task.result.number })}
									</Button>
								</>
							)}
							{archive && task.result && !task.result.deleted && <DeleteRevision {...archive} revisionId={task.result.id} />}
						</Stack>
					</Card>
				);
			})}
			<DialogShell
				opened={!!inspected?.result}
				onClose={() => setSelected(undefined)}
				size="lg"
				title={
					inspected?.result
						? t("pages.swarms.version", {
								author: labelOf(state, inspected.participantId) ?? labels?.[inspected.participantId],
								number: inspected.result.number,
							})
						: ""
				}
			>
				{inspected?.result && (
					<RevisionContent workspaceId={workspaceId} revision={inspected.result} completedAt={inspected.completedAtUtc} />
				)}
			</DialogShell>
		</SimpleGrid>
	);
}

export function DeleteRevision({
	revisionId,
	busy,
	send,
	onDeleted,
}: {
	revisionId: string;
	busy: boolean;
	send: SendCommand;
	onDeleted?: () => void;
}) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const remove = async () => {
		if (
			await confirm({
				title: t("pages.swarms.files.remove"),
				description: t("pages.swarms.files.removeHint", { id: revisionId }),
				confirmationText: t("pages.swarms.files.remove"),
				cancellationText: t("pages.swarms.keep"),
			})
		) {
			send({ action: "DeleteRevision", revisionId }, onDeleted);
		}
	};
	return (
		<Button variant="subtle" color="red" disabled={busy} onClick={remove}>
			{t("pages.swarms.files.remove")}
		</Button>
	);
}

export function RevisionContent({
	workspaceId,
	revision,
	completedAt,
}: {
	workspaceId: string;
	revision: NonNullable<SwarmTask["result"]>;
	completedAt?: number | null;
}) {
	const { t } = useTranslation();
	const query = useSwarmArtifact(workspaceId, revision.id);
	if (query.isPending) {
		return <Loader aria-label={t("pages.swarms.loading")} />;
	}
	if (query.isError) {
		return <InlineErrorAlert message={apiErrorMessage(query.error, t("pages.swarms.loadFailed"))} />;
	}
	return (
		<Stack style={{ overflowWrap: "anywhere" }}>
			<Text c="dimmed" size="xs">
				{completedAt != null && `${formatTimestamp(completedAt)} · `}
				{query.data.mediaType} · {formatBytes(revision.sizeBytes)}
			</Text>
			{query.data.isBase64 ? (
				<Text size="sm">{t("pages.swarms.files.binary")}</Text>
			) : (
				<Text component="div" mah={360} style={{ whiteSpace: "pre-wrap", overflowY: "auto" }}>
					{query.data.content}
				</Text>
			)}
			<Button
				variant="light"
				onClick={() => {
					const bytes = query.data.isBase64
						? Uint8Array.from(atob(query.data.content), (letter) => letter.charCodeAt(0))
						: query.data.content;
					saveBlob(
						new Blob([bytes], { type: "application/octet-stream" }),
						`${revision.id}.${query.data.isBase64 ? "bin" : "txt"}`,
					);
				}}
			>
				{t("pages.swarms.files.download")}
			</Button>
			<Text size="xs">{t("pages.swarms.revisionId", { id: revision.id, sequence: revision.sequence })}</Text>
			{revision.parentId && <Text size="xs">{t("pages.swarms.parent", { id: revision.parentId })}</Text>}
			<Code style={{ whiteSpace: "pre-wrap" }}>{t("pages.swarms.digest", { digest: query.data.contentHash })}</Code>
		</Stack>
	);
}
