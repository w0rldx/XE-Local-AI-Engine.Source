import { Button, Card, Group, MultiSelect, Select, SimpleGrid, Stack, Text, Textarea, Title } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { z } from "zod";

import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { FieldWithInfo } from "@/core/ui/components/FieldInfo/FieldInfo";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { RouteFields, SwarmExchange, WaitFields } from "@/features/swarms/components/SwarmExchange";
import {
	allTasks,
	canReceive,
	deliveryAllowed,
	keyed,
	labelOf,
	routeValid,
	type SendCommand,
	type SwarmCondition,
	type SwarmRoute,
	type SwarmState,
	unfinished,
} from "@/features/swarms/models/SwarmModels";

interface MailboxProps {
	state: SwarmState;
	restricted?: string[];
	stale?: boolean;
	active: boolean;
	busy: boolean;
	send: SendCommand;
}

export function SwarmMailbox(props: MailboxProps) {
	const { t } = useTranslation();
	const { state } = props;
	const [selected, setRecipient] = useState<string | null>(null);
	const members = state.participants.filter((member) => !member.retired);
	const current = members.find((member) => member.id === selected) ?? members[0];
	const recipient = current?.id ?? "";
	const messages = props.stale ? [] : (state.deliveries ?? []).filter((item) => item.recipientId === recipient);
	const consumed =
		state.tasks.findLast((task) => task.participantId === recipient && task.result)?.readThrough ?? current?.readThrough ?? 0;
	return (
		<Stack>
			<Select
				label={t("pages.swarms.recipient")}
				data={members.map((member) => ({ value: member.id, label: member.label }))}
				value={recipient}
				allowDeselect={false}
				onChange={(value) => {
					if (value) {
						setRecipient(value);
					}
				}}
			/>
			{recipient && state.status !== "Cancelled" && state.status !== "Exhausted" && (
				<>
					<Compose key={recipient} {...props} recipient={recipient} />
					<SwarmExchange key={`send-${recipient}`} {...props} recipient={recipient} />
				</>
			)}
			<Card withBorder={true}>
				<Stack gap="sm">
					<Title order={3} size="h4">
						{t("pages.swarms.deliveries")}
					</Title>
					{!props.stale && messages.length === 0 && (
						<Text size="sm" c="dimmed">
							{t("pages.swarms.emptyMail")}
						</Text>
					)}
					{messages.map((message) => {
						const source = allTasks(state).find((task) => task.id === message.sourceTaskId);
						const post = state.posts?.find((item) => item.id === message.postId);
						const file = state.files?.find((item) => item.revision.id === message.revisionId);
						const allowed = deliveryAllowed(state, message, props.restricted ?? []);
						const parent = state.posts?.find((item) => item.id === post?.parentId);
						const used = message.consumedBy || (message.text && message.sequence <= consumed);
						return (
							<Stack gap={2} key={message.id}>
								<Text size="xs" c="dimmed">
									#{message.sequence} ·{" "}
									{message.senderId ? labelOf(state, message.senderId) : t("pages.swarms.exchange.operator")}
									{post && (
										<>
											{" "}
											· {t(`pages.swarms.exchange.${post.kind}`, post.kind)} {post.key} {post.version && `v${post.version}`}
										</>
									)}
									{parent && <> · {t("pages.swarms.exchange.reply", { sequence: parent.sequence })}</>}
								</Text>
								<Text size="sm" style={{ whiteSpace: "pre-wrap" }}>
									{!allowed
										? t("pages.swarms.files.restricted")
										: (post?.text ??
											message.text ??
											file?.name ??
											t("pages.swarms.delivery", { number: source?.result?.number, id: message.revisionId }))}
								</Text>
								{allowed && (message.text || message.postId || message.subscriptionId) && (
									<Text size="xs" c="dimmed">
										{t(used ? "pages.swarms.usedNote" : "pages.swarms.pendingNote")}
										{post && !used && <> · {t("pages.swarms.exchange.expires", { time: formatTimestamp(post.expiresAtUtc) })}</>}
									</Text>
								)}
							</Stack>
						);
					})}
				</Stack>
			</Card>
		</Stack>
	);
}

function Compose({ state, active, busy, stale, send, recipient, restricted = [] }: MailboxProps & { recipient: string }) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const [text, setText] = useState("");
	const [inputTaskIds, setInputs] = useState<string[]>([]);
	const [route, setRoute] = useState<SwarmRoute | null>(null);
	const [waitFor, setWait] = useState<SwarmCondition | null>(null);
	const [action, setAction] = useState("Steer");
	const [invalid, setInvalid] = useState(false);
	const parent = state.participants.find((member) => member.id === recipient)?.parentId;
	const canAssign = !active && !state.tasks.some((task) => task.participantId === recipient && unfinished(task));
	const assigning = action === "Assign";
	const sources = state.tasks
		.filter(
			(task) =>
				task.result &&
				!task.result.deleted &&
				!restricted.includes(task.result.id) &&
				canReceive(state, task.participantId, recipient),
		)
		.map((task) => ({
			value: task.id,
			label: t("pages.swarms.version", { author: labelOf(state, task.participantId), number: task.result?.number }),
		}));
	const blocked =
		busy ||
		stale ||
		(assigning &&
			(!canAssign ||
				(route && !routeValid(state, route, recipient)) ||
				(waitFor && keyed(waitFor.kind) && !/^[a-zA-Z0-9._-]{1,48}$/.test(waitFor.key ?? "")) ||
				inputTaskIds.some((id) => !sources.some((source) => source.value === id))));
	const submit = () => {
		if (blocked) {
			return;
		}
		const parsed = z
			.string()
			.trim()
			.min(1)
			.max(assigning ? 1500 : 1000)
			.safeParse(text);
		if (!parsed.success) {
			setInvalid(true);
			return;
		}
		setInvalid(false);
		send(
			{
				action: assigning ? "Assign" : "Steer",
				participantId: recipient,
				text: parsed.data,
				inputTaskIds: assigning ? inputTaskIds : [],
				...(assigning ? { route, waitFor } : {}),
			},
			() => {
				setText("");
				setInputs([]);
				setAction("Steer");
				setRoute(null);
				setWait(null);
			},
		);
	};
	const changeGrant = async (senderId: string, enabled: boolean) => {
		if (
			enabled &&
			active &&
			!(await confirm({
				title: t("pages.swarms.revokeTitle"),
				description: t("pages.swarms.revokeHint"),
				confirmationText: t("pages.swarms.revoke"),
				cancellationText: t("common.cancel"),
			}))
		) {
			return;
		}
		send({ action: enabled ? "Revoke" : "Grant", senderId, participantId: recipient }, () => setInputs([]));
	};
	return (
		<SimpleGrid cols={{ base: 1, md: 2 }}>
			<Card withBorder={true}>
				<form
					onSubmit={(event) => {
						event.preventDefault();
						submit();
					}}
				>
					<Stack>
						<Title order={3} size="h4">
							{t("pages.swarms.direct")}
						</Title>
						{(canAssign || assigning) && (
							<Select
								label={t("pages.swarms.action")}
								allowDeselect={false}
								value={action}
								data={[
									{ value: "Steer", label: t("pages.swarms.note") },
									{ value: "Assign", label: t("pages.swarms.assign"), disabled: !canAssign },
								]}
								onChange={(value) => setAction(value ?? "Steer")}
							/>
						)}
						<Textarea
							disabled={busy}
							required={true}
							label={t(assigning ? "pages.swarms.instruction" : "pages.swarms.note")}
							description={t(assigning ? "pages.swarms.assignHelp" : "pages.swarms.noteHelp")}
							value={text}
							minRows={3}
							maxLength={assigning ? 1500 : 1000}
							error={invalid ? t("pages.swarms.invalidText") : undefined}
							onChange={(event) => setText(event.currentTarget.value)}
						/>
						{assigning && !stale && (
							<FieldWithInfo label={t("pages.swarms.inputs")} text={t("pages.swarms.inputsHelp")}>
								<MultiSelect
									label={t("pages.swarms.inputs")}
									data={sources}
									maxValues={4}
									value={inputTaskIds}
									onChange={setInputs}
								/>
							</FieldWithInfo>
						)}
						{assigning && !stale && (
							<>
								<WaitFields state={state} recipient={recipient} condition={waitFor} change={setWait} />
								<RouteFields state={state} sender={recipient} route={route} change={setRoute} />
							</>
						)}
						<Button type="submit" disabled={blocked}>
							{t(assigning ? "pages.swarms.assign" : "pages.swarms.send")}
						</Button>
					</Stack>
				</form>
			</Card>
			{!stale && state.participants.length > 1 && (
				<Card withBorder={true}>
					<Stack gap="sm">
						<Title order={3} size="h4">
							{t("pages.swarms.permissions", { name: labelOf(state, recipient) })}
						</Title>
						<Text size="sm" c="dimmed">
							{t("pages.swarms.permissionsHint")}
						</Text>
						{state.participants
							.filter(
								(member) =>
									!member.retired &&
									member.id !== recipient &&
									(!parent || parent === member.id) &&
									(!member.parentId || member.parentId === recipient),
							)
							.map((member) => {
								const enabled = canReceive(state, member.id, recipient);
								const watching = state.subscriptions?.find(
									(entry) => entry.enabled && entry.senderId === member.id && entry.recipientId === recipient,
								);
								return (
									<Group key={member.id} justify="space-between">
										<Stack gap={0}>
											<Text fw={500}>{member.label}</Text>
											<Text c="dimmed" size="xs">
												{t(enabled ? "pages.swarms.allowed" : "pages.swarms.denied")}
												{watching && (
													<> · {t("pages.swarms.exchange.through", { sequence: watching.acknowledgedThrough ?? 0 })}</>
												)}
											</Text>
										</Stack>
										{enabled && (
											<Button
												variant="subtle"
												size="xs"
												disabled={busy}
												onClick={() =>
													send({
														action: watching ? "Unsubscribe" : "Subscribe",
														senderId: member.id,
														participantId: recipient,
													})
												}
											>
												{t(watching ? "pages.swarms.exchange.stop" : "pages.swarms.exchange.subscribe")}
											</Button>
										)}
										<Button
											variant="light"
											size="xs"
											color={enabled ? "red" : undefined}
											disabled={busy || (!enabled && active)}
											aria-label={t(enabled ? "pages.swarms.revokeNamed" : "pages.swarms.grantNamed", { name: member.label })}
											onClick={() => changeGrant(member.id, enabled)}
										>
											{t(enabled ? "pages.swarms.revoke" : "pages.swarms.grant")}
										</Button>
									</Group>
								);
							})}
					</Stack>
				</Card>
			)}
		</SimpleGrid>
	);
}
