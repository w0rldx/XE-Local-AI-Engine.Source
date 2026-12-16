import { Button, Card, Group, Select, SimpleGrid, Stack, Text, Textarea, TextInput, Title } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { z } from "zod";

import type { GetSwarmResponse } from "@/core/api/generated";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { useSwarmOptions } from "@/features/swarms/hooks/useSwarmOptions";
import { labelOf, type SendCommand, type SwarmTask } from "@/features/swarms/models/SwarmModels";
import { useSwarmArtifact } from "@/features/swarms/queries/useSwarms";

interface Props {
	detail: GetSwarmResponse;
	active: boolean;
	busy: boolean;
	send: SendCommand;
}

export function SwarmMembers(props: Props) {
	const { detail, active, busy, send } = props;
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const state = detail.state;
	const open = state.status !== "Cancelled" && state.status !== "Exhausted";
	const room = open && state.participants.length < 8 && state.tasks.length < 24;
	const retire = async (id: string, name: string) => {
		if (
			await confirm({
				title: t("pages.swarms.members.retire", { name }),
				description: t("pages.swarms.members.retireHint"),
				confirmationText: t("pages.swarms.members.remove"),
				cancellationText: t("pages.swarms.keep"),
			})
		) {
			send({ action: "Retire", participantId: id });
		}
	};
	return (
		<Stack>
			<Text size="sm">{t("pages.swarms.members.policy")}</Text>
			<SimpleGrid cols={{ base: 1, md: 2 }}>
				{state.participants.map((member) => {
					const tasks = state.tasks.filter((item) => item.participantId === member.id);
					const ready = tasks.find(
						(item) => item.status === "Ready" && !item.effectId && !item.route && !item.waitFor && !item.childRequest,
					);
					return (
						<Card withBorder={true} key={member.id}>
							<Stack gap="sm">
								<Group justify="space-between">
									<Title order={3} size="h4">
										{member.label}
									</Title>
									{member.retired ? (
										<Text size="sm">{t("pages.swarms.status.Retired")}</Text>
									) : (
										<Button
											variant="subtle"
											color="red"
											size="compact-sm"
											disabled={busy}
											onClick={() => retire(member.id, member.label)}
										>
											{t("pages.swarms.members.retire", { name: member.label })}
										</Button>
									)}
								</Group>
								{member.parentId && (
									<Text size="sm">
										{t("pages.swarms.members.child", {
											name: labelOf(state, member.parentId),
											time: formatTimestamp(member.parentDeadlineUtc ?? 0),
										})}
									</Text>
								)}
								<Text>{member.objective}</Text>
								<Text size="sm" c="dimmed">
									{t("pages.swarms.network.binding", {
										version: member.definitionVersion,
										model: withoutRuntimeScheme(member.model ?? state.model),
									})}
								</Text>
								{room && !member.retired && !member.parentId && ready && (
									<Button
										variant="light"
										disabled={busy || active}
										onClick={() => send({ action: "OfferChild", taskId: ready.id })}
									>
										{t("pages.swarms.members.offer", { name: member.label })}
									</Button>
								)}
								{tasks
									.filter((item) => item.childRequest === "Offered" || item.childRequest === "Pending")
									.map((item) => (
										<Stack key={item.id} gap="xs">
											{item.childRequest === "Pending" && item.result && !detail.restrictedRevisions?.includes(item.result.id) ? (
												<ChildRequest {...props} task={item} room={room} />
											) : (
												<Text size="sm">{t("pages.swarms.members.offered")}</Text>
											)}
											<Button variant="light" disabled={busy} onClick={() => send({ action: "WithdrawChild", taskId: item.id })}>
												{t("pages.swarms.members.withdraw")}
											</Button>
										</Stack>
									))}
							</Stack>
						</Card>
					);
				})}
			</SimpleGrid>
			{room ? <Invite {...props} /> : <Text size="sm">{t("pages.swarms.members.closed")}</Text>}
		</Stack>
	);
}

function Invite({ detail, active, busy, send }: Props) {
	const { t } = useTranslation();
	const { definitions, choices, agentsFor } = useSwarmOptions();
	const [model, setModel] = useState(detail.state.model);
	const [definitionId, setDefinition] = useState<string | null>(null);
	const [label, setLabel] = useState("");
	const [objective, setObjective] = useState("");
	const agents = agentsFor(model);
	const saved = definitions.data?.find((item) => item.id === definitionId && agents.some((agent) => agent.id === item.id));
	const valid = saved && choices.some((item) => item.value === model) && objective.trim() && label.trim();
	return (
		<Card withBorder={true}>
			<Stack>
				<Title order={3} size="h4">
					{t("pages.swarms.members.invite")}
				</Title>
				<SimpleGrid cols={{ base: 1, md: 2 }}>
					<Select
						label={t("pages.swarms.model")}
						data={choices}
						value={model}
						allowDeselect={false}
						onChange={(value) => {
							if (value) {
								setModel(value);
								setDefinition(null);
							}
						}}
					/>
					<Select
						label={t("pages.swarms.definition")}
						value={saved?.id ?? null}
						data={agents.map(({ id, name }) => ({ value: id, label: name }))}
						onChange={setDefinition}
					/>
					<TextInput
						label={t("pages.swarms.label")}
						value={label}
						maxLength={60}
						onChange={(event) => setLabel(event.currentTarget.value)}
					/>
					<Textarea
						label={t("pages.swarms.objective")}
						value={objective}
						maxLength={1500}
						onChange={(event) => setObjective(event.currentTarget.value)}
					/>
				</SimpleGrid>
				{saved && (
					<Text size="sm">
						{t("pages.swarms.network.binding", { version: saved.version, model: withoutRuntimeScheme(model) })}
					</Text>
				)}
				<Button
					disabled={busy || active || !valid}
					onClick={() =>
						saved &&
						send(
							{
								action: "Invite",
								invite: {
									label: label.trim(),
									objective: objective.trim(),
									definitionId: saved.id,
									definitionVersion: saved.version,
									model,
								},
							},
							() => {
								setLabel("");
								setObjective("");
								setDefinition(null);
							},
						)
					}
				>
					{t("pages.swarms.members.invite")}
				</Button>
			</Stack>
		</Card>
	);
}

const request = z.object({ action: z.literal("RequestChild"), objective: z.string().trim().min(1).max(1500) }).strict();

function ChildRequest({ detail, task, active, busy, send, room }: Props & { task: SwarmTask; room: boolean }) {
	const { t } = useTranslation();
	const [label, setLabel] = useState("");
	const source = useSwarmArtifact(detail.workspaceId, task.result?.id ?? "");
	const parent = detail.state.participants.find((item) => item.id === task.participantId);
	if (source.isPending) {
		return <Text>{t("pages.swarms.loading")}</Text>;
	}
	const objective = childObjective(source.data?.content);
	if (!objective || !parent || source.isError) {
		return <Text>{t("pages.swarms.files.restricted")}</Text>;
	}
	return (
		<Stack>
			<Text size="sm">
				{t("pages.swarms.members.request", { name: parent.label, time: formatTimestamp(task.childDeadlineUtc ?? 0) })}
			</Text>
			<Text style={{ whiteSpace: "pre-wrap" }}>{objective}</Text>
			<TextInput
				label={t("pages.swarms.members.childName", { name: parent.label })}
				value={label}
				maxLength={60}
				onChange={(event) => setLabel(event.currentTarget.value)}
			/>
			<Button
				disabled={!room || active || busy || !label.trim()}
				onClick={() =>
					send({
						action: "Invite",
						taskId: task.id,
						invite: {
							definitionId: parent.definitionId,
							definitionVersion: parent.definitionVersion,
							model: parent.model ?? detail.state.model,
							label: label.trim(),
							objective,
							reasoningEffort: parent.reasoningEffort,
						},
					})
				}
			>
				{t("pages.swarms.members.accept")}
			</Button>
		</Stack>
	);
}

function childObjective(text: string | undefined) {
	try {
		return text ? request.safeParse(JSON.parse(text)).data?.objective : undefined;
	} catch {
		return undefined;
	}
}
