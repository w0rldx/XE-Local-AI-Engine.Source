import { Button, Card, Code, Group, Select, Stack, Text, Textarea, Title } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import type { GetSwarmResponse } from "@/core/api/generated";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { SwarmStatus } from "@/features/swarms/components/SwarmStatus";
import { useSwarmSummary } from "@/features/swarms/hooks/useSwarmSummary";
import { allTasks, labelOf, type SendCommand, type SwarmState, type SwarmTask } from "@/features/swarms/models/SwarmModels";
import { useSwarmApprovalInputs } from "@/features/swarms/queries/useSwarms";

interface Props {
	detail: GetSwarmResponse;
	active: boolean;
	busy: boolean;
	send: SendCommand;
}

type Effect = NonNullable<SwarmState["effects"]>[number];

export function SwarmActions(props: Props) {
	const { detail, active, busy, send } = props;
	const { state, providerTargets = [], toolOffers = [] } = detail;
	const providersFor = (member?: SwarmState["participants"][number]) =>
		!member?.reasoningEffort || member.reasoningEffort === "none" ? providerTargets : [];
	const toolsFor = (item: SwarmTask) =>
		toolOffers.filter((offer) => offer.participantId === item.participantId && item.inputTaskIds.length <= 1);
	const { t } = useTranslation();
	const [taskId, setTask] = useState<string | null>(null);
	const [target, setTarget] = useState<string | null>(null);
	const summary = target && detail.summaryTargets?.includes(target);
	const ready = state.tasks.filter((item) => {
		const member = state.participants.find((entry) => entry.id === item.participantId);
		return (
			item.status === "Ready" &&
			(!state.session ||
				(!item.coverage?.length &&
					!item.role?.facts?.length &&
					!item.maintenance &&
					item.inputTaskIds.every((id) =>
						allTasks(state).some((source) => source.id === id && source.participantId === item.participantId),
					))) &&
			!member?.parentId &&
			item.childRequest !== "Offered" &&
			!item.effectId &&
			!item.waitFor &&
			!item.route &&
			member &&
			(providersFor(member).length > 0 || toolsFor(item).length > 0)
		);
	});
	const task = ready.find((item) => item.id === taskId);
	const tools = task ? toolsFor(task) : [];
	const providers = providersFor(state.participants.find((entry) => entry.id === task?.participantId));
	return (
		<Stack>
			<Title order={3} size="h4">
				{t("pages.swarms.effects.title")}
			</Title>
			{providerTargets.length > 0 && <Text size="sm">{t("pages.swarms.effects.policy")}</Text>}
			{toolOffers.length > 0 && <Text size="sm">{t("pages.swarms.effects.toolPolicy")}</Text>}
			<Card withBorder={true}>
				<Stack>
					<Select
						label={t("pages.swarms.effects.task")}
						disabled={busy || active}
						value={task?.id ?? null}
						data={ready.map((item) => ({ value: item.id, label: labelOf(state, item.participantId) ?? "" }))}
						onChange={(value) => {
							setTask(value);
							setTarget(null);
						}}
					/>
					{task && <Text style={{ whiteSpace: "pre-wrap" }}>{task.instruction}</Text>}
					{task && tools.length > 0 && (
						<ToolProposal key={task.id} task={task} tools={tools} disabled={busy || active} send={send} />
					)}
					{providers.length > 0 && (
						<>
							<Select
								label={t("pages.swarms.effects.provider")}
								disabled={busy || active}
								value={target && providers.includes(target) ? target : null}
								data={providers}
								onChange={setTarget}
								searchable={true}
							/>
							{summary && <Text size="sm">{t("pages.swarms.summary.request")}</Text>}
							<Button
								disabled={busy || active || !task || !target || !providers.includes(target)}
								onClick={() =>
									task &&
									target &&
									send(
										{
											action: "Propose",
											proposal: { taskId: task.id, kind: "Inference", target, ...(summary ? { displaySummary: true } : {}) },
										},
										() => {
											setTask(null);
											setTarget(null);
										},
									)
								}
							>
								{t("pages.swarms.effects.prepare")}
							</Button>
						</>
					)}
				</Stack>
			</Card>
			{state.effects?.toReversed().map((effect) => (
				<EffectCard key={effect.id} {...props} effect={effect} />
			))}
		</Stack>
	);
}

function ToolProposal({
	task,
	tools,
	disabled,
	send,
}: {
	task: SwarmTask;
	tools: NonNullable<GetSwarmResponse["toolOffers"]>;
	disabled: boolean;
	send: SendCommand;
}) {
	const { t } = useTranslation();
	const [selected, setSelected] = useState<string | null>(null);
	const [args, setArgs] = useState("");
	const tool = tools.find((item) => item.name === selected);
	const fromRevision = task.inputTaskIds.length === 1;
	return (
		<>
			<Select
				label={t("pages.swarms.effects.tool")}
				value={tool?.name ?? null}
				disabled={disabled}
				data={tools.map((item) => item.name)}
				onChange={(value) => {
					setSelected(value);
					setArgs("");
				}}
			/>
			{tool && (
				<>
					<Code block={true}>{tool.parameterSchema}</Code>
					{fromRevision ? (
						<Text size="sm">{t("pages.swarms.effects.fromRevision")}</Text>
					) : (
						<Textarea
							label={t("pages.swarms.effects.args")}
							value={args}
							disabled={disabled}
							maxLength={4096}
							autosize={true}
							maxRows={10}
							onChange={(event) => setArgs(event.currentTarget.value)}
						/>
					)}
					<Button
						disabled={disabled || (!fromRevision && (!args.trim() || new TextEncoder().encode(args).length > 4096))}
						onClick={() =>
							send({
								action: "Propose",
								proposal: { kind: "Tool", target: tool.name, taskId: task.id, ...(fromRevision ? {} : { argumentsJson: args }) },
							})
						}
					>
						{t("pages.swarms.effects.prepareTool")}
					</Button>
				</>
			)}
		</>
	);
}

function LiveSummary({ workspaceId, attemptId }: { workspaceId: string; attemptId: string }) {
	const { t } = useTranslation();
	const { text, toggle } = useSwarmSummary(workspaceId, attemptId);
	return (
		<Stack gap="xs">
			<Button variant="light" onClick={toggle}>
				{t(text === null ? "pages.swarms.summary.watch" : "pages.swarms.summary.hide")}
			</Button>
			{text !== null && (
				<Text aria-live="off" style={{ whiteSpace: "pre-wrap", overflowWrap: "anywhere" }}>
					{text || t("pages.swarms.summary.waiting")}
				</Text>
			)}
		</Stack>
	);
}

function EffectCard({ detail, active, busy, send, effect }: Props & { effect: Effect }) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const { state } = detail;
	const task = state.tasks.find((item) => item.id === effect.request.taskId);
	const current = task?.effectId === effect.id;
	const isTool = effect.request.kind === "Tool";
	const offered = isTool
		? detail.toolOffers?.some((tool) => tool.participantId === effect.participantId && tool.name === effect.request.target)
		: detail.providerTargets?.includes(effect.request.target);
	const providerConsent = effect.request.displaySummary ? "pages.swarms.summary.confirm" : "pages.swarms.effects.confirm";
	const confirmKey = isTool ? "pages.swarms.effects.confirmTool" : providerConsent;
	const inputs = current && effect.status === "Proposed" ? task.inputTaskIds : [];
	const revisions = inputs.flatMap((id) => {
		const source = allTasks(state).find((item) => item.id === id)?.result;
		return source && !source.deleted && !detail.restrictedRevisions?.includes(source.id) ? [source.id] : [];
	});
	const documents = useSwarmApprovalInputs(detail.workspaceId, revisions);
	const visible = inputs.length === revisions.length && documents.every((doc) => doc.isSuccess && !doc.data.isBase64);
	const action = async (name: string) => {
		const label = t(`pages.swarms.effects.${name}`, name);
		if (
			(name === "ApproveAction" || name === "ReconcileAction") &&
			!(await confirm({
				title: label,
				confirmationText: label,
				cancellationText: t("pages.swarms.keep"),
				description: t(name === "ApproveAction" ? confirmKey : "pages.swarms.effects.reconcile", {
					destination: effect.destination,
					target: effect.request.target,
					digest: effect.digest,
					participant: labelOf(state, effect.participantId),
					workspace: state.title,
				}),
			}))
		) {
			return;
		}
		send({ action: name, decision: { effectId: effect.id, digest: effect.digest } });
	};
	return (
		<Card withBorder={true}>
			<Stack gap="sm">
				<Group justify="space-between">
					<Text fw={600}>
						{labelOf(state, effect.participantId)} · {effect.request.target}
					</Text>
					<SwarmStatus status={effect.status} />
				</Group>
				<Text>
					{effect.destination} · {effect.audience}
				</Text>
				<Text style={{ whiteSpace: "pre-wrap" }}>{task?.instruction}</Text>
				{effect.request.displaySummary && <Text size="sm">{t("pages.swarms.summary.request")}</Text>}
				{current &&
					task?.attemptId &&
					task.status === "Running" &&
					state.status === "Running" &&
					task.invocationId === effect.invocationId &&
					offered &&
					effect.status === "Dispatching" &&
					effect.request.displaySummary &&
					detail.summaryTargets?.includes(effect.request.target) && (
						<LiveSummary key={task.attemptId} workspaceId={detail.workspaceId} attemptId={task.attemptId} />
					)}
				{effect.request.argumentsJson && <Code block={true}>{effect.request.argumentsJson}</Code>}
				{!visible && (
					<Text>{documents.some((doc) => doc.isPending) ? t("pages.swarms.loading") : t("pages.swarms.files.restricted")}</Text>
				)}
				{visible &&
					documents.map((doc, index) => (
						<Code block={true} key={revisions[index]}>
							{doc.data?.content}
						</Code>
					))}
				{effect.lineage.length > 0 && (
					<Text size="xs">{t("pages.swarms.effects.lineage", { revisions: effect.lineage.join(", ") })}</Text>
				)}
				<Text size="xs">{t("pages.swarms.digest", { digest: effect.digest })}</Text>
				<Text size="xs">{t("pages.swarms.exchange.expires", { time: formatTimestamp(effect.expiresAtUtc) })}</Text>
				{current && (
					<Group>
						{effect.status === "Proposed" && (
							<>
								<Button disabled={busy || active || !offered || !visible} onClick={() => action("ApproveAction")}>
									{t("pages.swarms.effects.ApproveAction")}
								</Button>
								<Button variant="light" disabled={busy} onClick={() => action("DenyAction")}>
									{t("pages.swarms.effects.DenyAction")}
								</Button>
							</>
						)}
						{(effect.status === "Approved" || effect.status === "Dispatching") && (
							<Button disabled={busy} color="red" variant="light" onClick={() => action("RevokeAction")}>
								{t("pages.swarms.effects.RevokeAction")}
							</Button>
						)}
						{effect.status === "Indeterminate" && (
							<Button disabled={busy || active} onClick={() => action("ReconcileAction")}>
								{t("pages.swarms.effects.ReconcileAction")}
							</Button>
						)}
						{task?.status === "EffectBlocked" && effect.status !== "Indeterminate" && (
							<Button disabled={busy || active} variant="light" onClick={() => action("UseLocal")}>
								{t("pages.swarms.effects.UseLocal")}
							</Button>
						)}
					</Group>
				)}
			</Stack>
		</Card>
	);
}
