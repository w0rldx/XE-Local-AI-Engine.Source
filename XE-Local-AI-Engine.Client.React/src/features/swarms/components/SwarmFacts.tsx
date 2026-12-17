import {
	Alert,
	Button,
	Card,
	Code,
	Group,
	MultiSelect,
	Select,
	SimpleGrid,
	Stack,
	Text,
	Textarea,
	TextInput,
	Title,
} from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { z } from "zod";

import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { FieldWithInfo } from "@/core/ui/components/FieldInfo/FieldInfo";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { RevisionContent } from "@/features/swarms/components/SwarmBoard";
import {
	allTasks,
	audienceOptions,
	labelOf,
	type SendCommand,
	type SwarmAction,
	type SwarmState,
} from "@/features/swarms/models/SwarmModels";
import { useSwarmFact } from "@/features/swarms/queries/useSwarms";

interface Props {
	state: SwarmState;
	version: number;
	workspaceId: string;
	send: SendCommand;
	disabled: boolean;
	stale: boolean;
	restricted: string[];
}

type Fact = NonNullable<NonNullable<SwarmState["session"]>["facts"]>[number];
type Request = NonNullable<SwarmAction["fact"]>;
const keyPattern = z.string().regex(/^[A-Za-z0-9._-]{1,48}$/);
const exactText = z
	.string()
	.refine((value) => value.trim().length > 0 && !value.includes("\0") && new TextEncoder().encode(value).length <= 8192);

export function SwarmFacts(props: Props) {
	const { t } = useTranslation();
	const facts = props.state.session?.facts ?? [];
	const [selected, setSelected] = useState<string | null>(facts.at(-1)?.id ?? "new");
	const current = facts.find((item) => item.id === selected) ?? (selected === "new" ? undefined : facts.at(-1));
	return (
		<Stack>
			<Alert>{t("pages.swarms.facts.intro")}</Alert>
			<Select
				label={t("pages.swarms.facts.inspect")}
				data={[
					{ value: "new", label: t("pages.swarms.facts.new") },
					...facts.map((item) => ({ value: item.id, label: `${item.kind}.${item.key} · v${item.version}` })),
				]}
				allowDeselect={false}
				value={current?.id ?? "new"}
				onChange={setSelected}
			/>
			<FactEditor key={current?.id ?? "new"} {...props} current={current} saved={() => setSelected(current?.id ?? null)} />
		</Stack>
	);
}

function FactEditor({
	state,
	version,
	workspaceId,
	disabled: busy,
	stale,
	restricted,
	send,
	current,
	saved,
}: Props & { current?: Fact; saved: () => void }) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const disabled = busy || state.status === "Cancelled";
	const [kind, setKind] = useState(current?.kind ?? "Environment");
	const [key, setKey] = useState(current?.key ?? "");
	const [draft, setDraft] = useState({ value: "", version: current?.version });
	const { value } = draft;
	const changed = value !== "" && draft.version !== current?.version;
	const defaults = {
		version: current?.version,
		type: current?.type ?? "Text",
		audience: current?.audience ?? [],
		origin: null as string | null,
		selected: current?.version ?? "1",
	};
	const [options, setOptions] = useState(defaults);
	const active = options.version === current?.version ? options : defaults;
	const { type, origin, selected } = active;
	const update = (patch: Partial<typeof defaults>) => setOptions({ ...active, ...patch });
	const history = useSwarmFact(workspaceId, state, stale ? undefined : current?.id, selected, version);
	const reading = stale || history.isError ? undefined : history.data;
	const { entries, eligible } = audienceOptions(state);
	const audience = eligible(active.audience);
	const names = (ids: string[]) => ids.map((id) => labelOf(state, id) ?? id).join(", ") || t("pages.swarms.documents.private");
	const candidates = allTasks(state).filter(
		(task) => task.result && !task.result.deleted && !restricted.includes(task.result.id),
	);
	const answer = candidates.find((task) => task.result?.id === origin);
	const sources = state.session?.sources?.filter((source) => !source.stale) ?? [];
	const post = state.posts?.findLast((item) => item.key === key && item.kind === kind);
	const origins = [
		...candidates.flatMap((task) =>
			task.result
				? [
						{
							value: task.result.id,
							label: t("pages.swarms.version", { author: labelOf(state, task.participantId), number: task.result.number }),
						},
					]
				: [],
		),
		...sources.map((source) => ({ value: source.id, label: `${source.name} · ${source.id.slice(0, 8)}` })),
		...(post ? [{ value: post.id, label: t("pages.swarms.facts.post", { version: post.version }) }] : []),
	];
	const valid =
		!changed &&
		keyPattern.safeParse(key).success &&
		exactText.safeParse(value).success &&
		(!origin || origins.some((item) => item.value === origin));
	const commit = async (action: "ConfirmFact" | "WithdrawFact", changes: Partial<Request>, title: string) => {
		const request = { kind, key, expectedVersion: current?.version ?? "0", ...changes };
		if (
			await confirm({
				title,
				description: t("pages.swarms.facts.confirm", {
					key: `${kind}.${key}`,
					version: request.expectedVersion,
					audience: names(request.audience ?? []),
				}),
				confirmationText: title,
				cancellationText: t("pages.swarms.keep"),
			})
		) {
			send({ action, fact: request }, () => {
				setDraft({ value: "", version: current?.version });
				saved();
			});
		}
	};
	const submit = () => {
		if (!valid || disabled || stale) {
			return;
		}
		return commit(
			"ConfirmFact",
			{
				type,
				value,
				audience,
				...(origin && origin === post?.id
					? { postId: origin }
					: answer
						? { revisionId: origin }
						: origin
							? { sourceId: origin }
							: {}),
			},
			t("pages.swarms.facts.apply"),
		);
	};
	return (
		<Stack>
			{current && !stale && (
				<Card withBorder={true}>
					<Stack gap="xs">
						<Group justify="space-between">
							<Title order={3} size="h4">
								{t("pages.swarms.facts.version", { selected, current: current.version })}
							</Title>
							<Group gap="xs">
								<Button
									size="xs"
									variant="default"
									disabled={selected === "1"}
									onClick={() => update({ selected: String(BigInt(selected) - 1n) })}
								>
									{t("pages.swarms.facts.previous")}
								</Button>
								<Button
									size="xs"
									variant="default"
									disabled={selected === current.version}
									onClick={() => update({ selected: String(BigInt(selected) + 1n) })}
								>
									{t("pages.swarms.facts.next")}
								</Button>
							</Group>
						</Group>
						{history.isError && <Alert color="orange">{t("pages.swarms.facts.unavailable")}</Alert>}
						{reading && (
							<>
								<Text size="sm">
									{formatTimestamp(reading.fact.updatedAtUtc)} · {reading.fact.type} · {names(reading.fact.audience ?? [])}
								</Text>
								<Text size="xs" c="dimmed" style={{ overflowWrap: "anywhere" }}>
									{t("pages.swarms.facts.by", {
										owner: reading.fact.ownerId,
										source:
											reading.fact.revisionId ?? reading.fact.postId ?? reading.fact.sourceId ?? t("pages.swarms.facts.operator"),
										author: labelOf(state, reading.fact.authorId ?? null) ?? t("pages.swarms.facts.operator"),
									})}
								</Text>
								{reading.fact.restoredFrom && (
									<Text size="sm">{t("pages.swarms.facts.restored", { version: reading.fact.restoredFrom })}</Text>
								)}
								{reading.fact.withdrawn ? (
									<Text>{t("pages.swarms.facts.withdrawn")}</Text>
								) : (
									<Code block={true} style={{ whiteSpace: "pre-wrap", overflowWrap: "anywhere" }}>
										{reading.value}
									</Code>
								)}
							</>
						)}
						<Group>
							{reading && !reading.fact.withdrawn && selected !== current.version && (
								<Button
									disabled={disabled}
									variant="light"
									onClick={() => commit("ConfirmFact", { restoreVersion: selected, audience }, t("pages.swarms.facts.restore"))}
								>
									{t("pages.swarms.facts.restore")}
								</Button>
							)}
							{!current.withdrawn && (
								<Button
									variant="light"
									color="red"
									disabled={busy}
									onClick={() => commit("WithdrawFact", {}, t("pages.swarms.facts.withdraw"))}
								>
									{t("pages.swarms.facts.withdraw")}
								</Button>
							)}
						</Group>
					</Stack>
				</Card>
			)}
			<SimpleGrid cols={{ base: 1, sm: 2 }}>
				<Select
					label={t("pages.swarms.facts.kind")}
					disabled={disabled || Boolean(current)}
					allowDeselect={false}
					value={kind}
					onChange={(v) => {
						if (v) {
							setKind(v);
							update({ origin: null });
						}
					}}
					data={[
						{ value: "Environment", label: t("pages.swarms.facts.environment") },
						{ value: "Blackboard", label: t("pages.swarms.facts.blackboard") },
					]}
				/>
				<TextInput
					label={t("pages.swarms.facts.key")}
					description={t("pages.swarms.facts.keyHint")}
					disabled={disabled || Boolean(current)}
					maxLength={48}
					value={key}
					onChange={(event) => {
						setKey(event.currentTarget.value);
						update({ origin: null });
					}}
				/>
			</SimpleGrid>
			<FieldWithInfo label={t("pages.swarms.facts.origin")} text={t("pages.swarms.facts.originHint")}>
				<Select
					label={t("pages.swarms.facts.origin")}
					disabled={disabled}
					clearable={true}
					data={origins}
					value={origin}
					onChange={(origin) => update({ origin })}
				/>
			</FieldWithInfo>
			{!stale && answer?.result && (
				<>
					<Text fw={500}>{t("pages.swarms.facts.proposed")}</Text>
					<RevisionContent workspaceId={workspaceId} revision={answer.result} />
				</>
			)}
			{!stale && post && origin === post.id && <Code block={true}>{post.text ?? post.revisionId}</Code>}
			<Select
				label={t("pages.swarms.facts.type")}
				disabled={disabled}
				allowDeselect={false}
				value={type}
				onChange={(v) => v && update({ type: v })}
				data={[
					{ value: "Text", label: t("pages.swarms.facts.text") },
					{ value: "Json", label: "JSON" },
				]}
			/>
			<Textarea
				label={t("pages.swarms.facts.value")}
				description={t("pages.swarms.facts.valueHint")}
				disabled={disabled}
				value={value}
				onChange={(event) => setDraft({ value: event.currentTarget.value, version: changed ? draft.version : current?.version })}
				minRows={3}
			/>
			{changed && current && (
				<Alert color="orange">
					<Stack gap="xs">
						{t("pages.swarms.facts.changed", { version: current.version })}
						<Button
							variant="light"
							disabled={disabled || stale || !reading || selected !== current.version}
							onClick={() => setDraft({ value, version: current.version })}
						>
							{t("pages.swarms.facts.reviewDraft", { version: current.version })}
						</Button>
					</Stack>
				</Alert>
			)}
			<MultiSelect
				label={t("pages.swarms.facts.audience")}
				description={t("pages.swarms.facts.audienceHint")}
				data={entries}
				disabled={disabled}
				value={audience}
				onChange={(audience) => update({ audience })}
			/>
			<Group>
				<Button disabled={disabled || stale || !valid} onClick={submit}>
					{t("pages.swarms.facts.apply")}
				</Button>
			</Group>
		</Stack>
	);
}
