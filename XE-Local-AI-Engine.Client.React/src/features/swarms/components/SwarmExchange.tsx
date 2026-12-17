import { Button, Card, Fieldset, MultiSelect, Select, Stack, Text, Textarea, TextInput, Title } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import {
	canReceive,
	keyed,
	routeValid,
	type SendCommand,
	type SwarmCondition,
	type SwarmRoute,
	type SwarmState,
	sharedVersion,
	unfinished,
} from "@/features/swarms/models/SwarmModels";

interface Props {
	state: SwarmState;
	recipient: string;
}

const kinds = ["Message", "Blackboard", "Environment"];

export function SwarmExchange({
	state,
	busy,
	stale,
	send,
	recipient,
}: Props & { busy: boolean; stale?: boolean; send: SendCommand }) {
	const { t } = useTranslation();
	const [text, setText] = useState("");
	const [route, setRoute] = useState<SwarmRoute>({ kind: "Message", recipients: [recipient] });
	const blocked = busy || stale || !text.trim() || !routeValid(state, route);
	return (
		<Card withBorder={true}>
			<Stack>
				<Title order={3} size="h4">
					{t("pages.swarms.exchange.compose")}
				</Title>
				{!stale && <RouteFields state={state} route={route} change={(next) => next && setRoute(next)} />}
				<Textarea
					label={t("pages.swarms.exchange.content")}
					disabled={busy}
					maxLength={1000}
					value={text}
					minRows={2}
					onChange={(event) => setText(event.currentTarget.value)}
				/>
				<Text size="sm" c="dimmed">
					{t("pages.swarms.exchange.hint")}
				</Text>
				<Button
					disabled={blocked}
					onClick={() =>
						send({ action: "Send", text: text.trim(), route }, () => {
							setText("");
							setRoute({ kind: "Message", recipients: [recipient] });
						})
					}
				>
					{t("pages.swarms.exchange.deliver")}
				</Button>
			</Stack>
		</Card>
	);
}

export function RouteFields({
	state,
	sender,
	route,
	change,
}: {
	state: SwarmState;
	sender?: string;
	route: SwarmRoute | null;
	change: (route: SwarmRoute | null) => void;
}) {
	const { t } = useTranslation();
	const current = route ? sharedVersion(state, route.kind, route.key) : 0;
	const recipients = state.participants.filter(
		(member) =>
			!member.retired &&
			(!sender || canReceive(state, sender, member.id)) &&
			(route?.kind !== "Delegate" || !state.tasks.some((task) => task.participantId === member.id && unfinished(task))),
	);
	return (
		<>
			<Select
				label={t(sender ? "pages.swarms.exchange.route" : "pages.swarms.exchange.kind")}
				allowDeselect={false}
				value={route?.kind ?? "Private"}
				data={(sender ? ["Private", ...kinds, "Delegate"] : kinds).map((value) => ({
					value,
					label: t(`pages.swarms.exchange.${value}`, value),
				}))}
				onChange={(value) =>
					change(value && value !== "Private" ? { kind: value, recipients: sender ? [] : (route?.recipients ?? []) } : null)
				}
			/>
			{route && (
				<>
					<MultiSelect
						label={t("pages.swarms.exchange.recipients")}
						value={route.recipients}
						maxValues={route.kind === "Delegate" ? 1 : 4}
						data={recipients.map((member) => ({ value: member.id, label: member.label }))}
						onChange={(values) => change({ ...route, recipients: values })}
						description={sender ? t("pages.swarms.exchange.grantHint") : undefined}
					/>
					{keyed(route.kind) && (
						<>
							<TextInput
								label={t("pages.swarms.exchange.key")}
								value={route.key ?? ""}
								maxLength={48}
								description={t("pages.swarms.exchange.keyHint")}
								onChange={(event) => {
									const key = event.currentTarget.value;
									change({ ...route, key, expectedVersion: sharedVersion(state, route.kind, key) });
								}}
							/>
							{route.key &&
								(route.expectedVersion === current ? (
									<Text size="sm">{t("pages.swarms.exchange.head", { version: current })}</Text>
								) : (
									<Button variant="light" onClick={() => change({ ...route, expectedVersion: current })}>
										{t("pages.swarms.exchange.refresh", { version: current })}
									</Button>
								))}
						</>
					)}
				</>
			)}
		</>
	);
}

export function WaitFields({
	state,
	recipient,
	condition,
	change,
}: Props & {
	condition: SwarmCondition | null;
	change: (condition: SwarmCondition | null) => void;
}) {
	const { t } = useTranslation();
	const subscribed = state.subscriptions?.some((item) => item.recipientId === recipient && item.enabled);
	return (
		<Fieldset legend={t("pages.swarms.exchange.start")}>
			<Stack gap="xs">
				<Select
					label={t("pages.swarms.exchange.when")}
					allowDeselect={false}
					value={condition?.kind ?? "Ready"}
					data={["Ready", ...kinds, "Published"].map((value) => ({
						value,
						label: t(`pages.swarms.exchange.${value}`, value),
						disabled: value === "Published" && !subscribed,
					}))}
					onChange={(value) => change(value && value !== "Ready" ? { kind: value } : null)}
				/>
				{condition && (
					<>
						{keyed(condition.kind) && (
							<TextInput
								label={t("pages.swarms.exchange.key")}
								value={condition.key ?? ""}
								maxLength={48}
								description={t("pages.swarms.exchange.keyHint")}
								onChange={(event) => change({ ...condition, key: event.currentTarget.value })}
							/>
						)}
						<Select
							label={t("pages.swarms.exchange.sender")}
							value={condition.senderId ?? null}
							clearable={true}
							placeholder={t("pages.swarms.exchange.any")}
							data={state.participants
								.filter(
									(member) =>
										canReceive(state, member.id, recipient) &&
										(condition.kind !== "Published" ||
											state.subscriptions?.some(
												(item) => item.enabled && item.recipientId === recipient && item.senderId === member.id,
											)),
								)
								.map((member) => ({ value: member.id, label: member.label }))}
							onChange={(value) => change({ ...condition, senderId: value })}
						/>
					</>
				)}
			</Stack>
		</Fieldset>
	);
}
