import { Alert, Button, Card, Group, Select, Stack, Text } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import type { SendCommand, SwarmState } from "@/features/swarms/models/SwarmModels";
import { useSwarmMemory } from "@/features/swarms/queries/useSwarms";

interface Props {
	state: SwarmState;
	workspaceId: string;
	version: number;
	disabled: boolean;
	send: SendCommand;
}

export function SwarmMemory({ state, workspaceId, version, disabled, send }: Props) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const [selected, setSelected] = useState<string | null>(null);
	const roster = state.participants.filter((member) => !member.retired && !member.parentId);
	const member = roster.find((entry) => entry.id === selected) ?? roster[0];
	const role = state.session?.plan.roles.find((entry) => entry.participantId === member?.id);
	const current = state.tasks.find((task) => task.participantId === member?.id && !task.maintenance);
	const pending = state.tasks.find((task) => task.maintenance);
	const memory = useSwarmMemory(workspaceId, state, member?.id, version, Boolean(member?.memory));
	if (!member) {
		return null;
	}
	const participantId = member.id;
	const unavailable = disabled || Boolean(pending) || !member.head;
	const forget = async () => {
		if (
			await confirm({
				title: t("pages.swarms.memory.forget"),
				description: t("pages.swarms.memory.forgetHint"),
				confirmationText: t("pages.swarms.memory.forget"),
				cancellationText: t("pages.swarms.keep"),
			})
		) {
			send({ action: "ForgetMemory", participantId });
		}
	};
	return (
		<Stack>
			<Select
				label={t("pages.swarms.memory.who")}
				allowDeselect={false}
				value={participantId}
				onChange={setSelected}
				data={roster.map((item) => ({ value: item.id, label: item.label }))}
			/>
			<Text>{t("pages.swarms.memory.hint")}</Text>
			{role?.independent && <Alert color="blue">{t("pages.swarms.memory.independent")}</Alert>}
			{current?.pressurePercent != null && (
				<Text>{t("pages.swarms.memory.pressure", { percent: current.pressurePercent, omitted: current.omittedTurns ?? 0 })}</Text>
			)}
			{pending?.participantId === participantId && (
				<Alert>
					{t("pages.swarms.memory.processing", {
						through: Math.max(pending.progress?.through ?? 0, pending.rebuildThrough ?? 0),
					})}
				</Alert>
			)}
			{member.memory && memory.isError && (
				<InlineErrorAlert message={apiErrorMessage(memory.error, t("pages.swarms.memory.restricted"))} />
			)}
			{member.memory && !memory.isError && memory.data && (
				<Card withBorder={true}>
					<Stack gap="sm">
						<Text fw={600}>
							{t("pages.swarms.memory.covered", {
								through: memory.data.cursor.through,
								omitted: (memory.data.cursor.omitted ?? 0) + Math.max(0, (member.skipThrough ?? 0) - memory.data.cursor.through),
							})}
						</Text>
						<Text size="sm" c="dimmed">
							{t("pages.swarms.memory.source", {
								id: memory.data.cursor.sourceId,
								start: memory.data.start,
								end: memory.data.end,
								total: memory.data.total,
							})}
						</Text>
						<Text size="sm">
							{t("pages.swarms.memory.usage", {
								model: memory.data.cursor.model,
								input: memory.data.cursor.inputTokens ?? "–",
								output: memory.data.cursor.outputTokens ?? "–",
								window: memory.data.cursor.timing?.contextTokens ?? "–",
								finish: memory.data.cursor.finishReason,
							})}
						</Text>
						<Text style={{ whiteSpace: "pre-wrap" }}>{memory.data.text}</Text>
					</Stack>
				</Card>
			)}
			{!member.memory && <Text c="dimmed">{t("pages.swarms.memory.empty")}</Text>}
			<Group>
				<Button
					disabled={unavailable || (member.head?.number ?? 0) <= Math.max(member.memory?.through ?? 0, member.skipThrough ?? 0)}
					onClick={() => send({ action: "Compact", participantId })}
				>
					{t("pages.swarms.memory.compact")}
				</Button>
				<Button variant="default" disabled={unavailable} onClick={() => send({ action: "RebuildMemory", participantId })}>
					{t("pages.swarms.memory.rebuild")}
				</Button>
				<Button
					variant="default"
					disabled={disabled || !role || role.compaction === "Off"}
					onClick={() => send({ action: "DisableCompaction", participantId })}
				>
					{t("pages.swarms.memory.disable")}
				</Button>
				<Button
					color="red"
					variant="subtle"
					disabled={disabled || (!member.memory && pending?.participantId !== member.id)}
					onClick={forget}
				>
					{t("pages.swarms.memory.forget")}
				</Button>
			</Group>
			<Text size="sm" c="dimmed">
				{t("pages.swarms.memory.calls")}
			</Text>
		</Stack>
	);
}
