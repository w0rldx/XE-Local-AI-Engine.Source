import {
	Alert,
	Button,
	Checkbox,
	Fieldset,
	Group,
	MultiSelect,
	Select,
	SimpleGrid,
	Stack,
	Text,
	Textarea,
	TextInput,
} from "@mantine/core";
import { useRef, useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type { GetSwarmResponse } from "@/core/api/generated";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { FieldWithInfo } from "@/core/ui/components/FieldInfo/FieldInfo";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { SwarmBoard } from "@/features/swarms/components/SwarmBoard";
import {
	canReceive,
	labelOf,
	type SendCommand,
	type SwarmAction,
	type SwarmState,
	unfinished,
} from "@/features/swarms/models/SwarmModels";
import { useSwarmRound } from "@/features/swarms/queries/useSwarms";

type Session = NonNullable<SwarmState["session"]>;
type Role = Session["plan"]["roles"][number];
type Limits = NonNullable<SwarmAction["limits"]>;

interface Props extends Pick<GetSwarmResponse, "factIdsByParticipant"> {
	state: SwarmState;
	send: SendCommand;
	disabled: boolean;
}

export function SwarmRounds({ version, ...props }: Props & { version: number }) {
	const { t } = useTranslation();
	const { state, send, disabled } = props;
	const session = state.session;
	const region = useRef<HTMLDivElement>(null);
	const focusAfterSave = () => {
		if (document.activeElement === document.body) {
			region.current?.focus();
		}
	};
	if (!session) {
		return (
			<Stack>
				<Text>{t("pages.swarms.rounds.adoption")}</Text>
				<Button disabled={disabled} onClick={() => send({ action: "EnableRounds" })}>
					{t("pages.swarms.rounds.enable")}
				</Button>
			</Stack>
		);
	}
	const left = (limit: string, used: string | undefined) => (BigInt(limit) - BigInt(used ?? "0")).toString();
	const limits = session.limits;
	const remaining = [
		limits?.rounds && t("pages.swarms.rounds.remainingRounds", { value: left(limits.rounds, session.round) }),
		limits?.tasks && t("pages.swarms.rounds.remainingTasks", { value: left(limits.tasks, session.tasks) }),
		limits?.attempts && t("pages.swarms.rounds.remainingAttempts", { value: left(limits.attempts, session.attempts) }),
		state.deadlineUtc && t("pages.swarms.rounds.deadline", { value: formatTimestamp(state.deadlineUtc) }),
	].filter(Boolean);
	return (
		<Stack ref={region} role="region" aria-label={t("pages.swarms.rounds.title")} tabIndex={-1}>
			{remaining.length > 0 && <Text size="sm">{remaining.join(" · ")}</Text>}
			<RoundWarnings state={state} warnings={session.warnings} />
			<RoundEditor key={version} {...props} session={session} onSaved={focusAfterSave} />
		</Stack>
	);
}

function RoundWarnings({
	state,
	warnings,
	labels,
}: {
	state: SwarmState;
	warnings: Session["warnings"];
	labels?: Record<string, string>;
}) {
	const { t } = useTranslation();
	return (
		<>
			{" "}
			{warnings?.map((warning) => (
				<Alert key={warning.revisionId + warning.reason + warning.evidence} color="orange">
					{labelOf(state, warning.participantId) ?? labels?.[warning.participantId]} ·{" "}
					{t(`pages.swarms.rounds.warning.${warning.reason}`, warning.reason)} · {warning.evidence} {warning.previousRevisionId}{" "}
					{warning.revisionId}
				</Alert>
			))}
		</>
	);
}

function RunControls({
	state,
	session,
	send,
	disabled,
	finished,
	started,
	changed,
	missing,
}: Props & {
	finished: boolean;
	started: boolean;
	changed: boolean;
	missing: boolean;
	session: Session;
}) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const [limits, setLimits] = useState<Limits>(() => session.limits ?? { mode: "Manual" });
	const automatic = limits.mode !== "Manual";
	const unsaved = changed && (automatic || !finished);
	const needsInputs = missing && (automatic || (!finished && !started));
	const open = limits.mode === "Open";
	const fields = [
		{ key: "rounds", label: t("pages.swarms.rounds.rounds") },
		{ key: "tasks", label: t("pages.swarms.rounds.tasks") },
		{ key: "attempts", label: t("pages.swarms.rounds.attempts") },
		{ key: "seconds", label: t("pages.swarms.rounds.seconds") },
		{ key: "reviewEvery", label: t("pages.swarms.rounds.review") },
	] as const;
	const invalid =
		fields.some(({ key }) => limits[key] && !/^[1-9][0-9]{0,18}$/.test(limits[key])) ||
		(limits.mode === "Limited" && !limits.rounds && !limits.tasks && !limits.attempts && !limits.seconds);
	const submit = async () => {
		if (
			finished &&
			!automatic &&
			changed &&
			!(await confirm({
				title: t("components.dialogShell.unsavedTitle"),
				description: t("pages.swarms.rounds.discardHint"),
				confirmationText: t("pages.swarms.rounds.discard"),
				cancellationText: t("common.cancel"),
			}))
		) {
			return;
		}
		if (
			automatic &&
			!(await confirm({
				title: t(open ? "pages.swarms.rounds.open" : "pages.swarms.rounds.limited"),
				description: [
					t(open ? "pages.swarms.rounds.confirmOpen" : "pages.swarms.rounds.confirmLimited"),
					...fields.filter(({ key }) => !!limits[key]).map(({ key, label }) => [label, limits[key]].join(" · ")),
					t("pages.swarms.rounds.plan"),
					...session.plan.roles.map((role) => [labelOf(state, role.participantId), role.instruction].join(" · ")),
				].join("\n"),
				confirmationText: t("pages.swarms.rounds.startAuto"),
				cancellationText: t("pages.swarms.keep"),
			}))
		) {
			return;
		}
		send({ action: "RunRounds", limits });
	};
	return (
		<Fieldset legend={t("pages.swarms.rounds.continue")}>
			<Stack>
				<FieldWithInfo label={t("pages.swarms.rounds.mode")} text={t("pages.swarms.rounds.modeHelp")}>
					<Select
						label={t("pages.swarms.rounds.mode")}
						disabled={disabled}
						allowDeselect={false}
						value={limits.mode}
						data={[
							{ value: "Manual", label: t("pages.swarms.rounds.manual") },
							{ value: "Limited", label: t("pages.swarms.rounds.limited") },
							{ value: "Open", label: t("pages.swarms.rounds.open") },
						]}
						onChange={(mode) =>
							mode &&
							setLimits(
								mode === "Open"
									? { mode, reviewEvery: limits.reviewEvery, pauseOnWarning: limits.pauseOnWarning }
									: { ...limits, mode },
							)
						}
					/>
				</FieldWithInfo>
				<Text size="sm" c="dimmed">
					{t("pages.swarms.rounds.totals")}
				</Text>
				<SimpleGrid cols={{ base: 1, sm: 3 }}>
					{fields
						.filter(({ key }) => (key === "reviewEvery" ? automatic : !open))
						.map(({ key, label }) => (
							<FieldWithInfo key={key} label={label} text={t(`pages.swarms.rounds.help.${key}`)}>
								<TextInput
									label={label}
									disabled={disabled}
									inputMode="numeric"
									maxLength={19}
									value={limits[key] ?? ""}
									placeholder={t("pages.swarms.rounds.none")}
									onChange={(event) => {
										const value = event.currentTarget.value;
										setLimits({ ...limits, [key]: value || null });
									}}
								/>
							</FieldWithInfo>
						))}
				</SimpleGrid>
				{automatic && (
					<Checkbox
						label={t("pages.swarms.rounds.pauseOnWarning")}
						checked={limits.pauseOnWarning ?? false}
						disabled={disabled}
						onChange={(event) => setLimits({ ...limits, pauseOnWarning: event.currentTarget.checked })}
					/>
				)}
				{open && <Alert color="orange">{t("pages.swarms.rounds.confirmOpen")}</Alert>}
				{invalid && <Alert color="orange">{t("pages.swarms.rounds.invalid")}</Alert>}
				{unsaved && <Alert color="orange">{t("pages.swarms.rounds.unsaved")}</Alert>}
				<Button disabled={disabled || invalid || unsaved || needsInputs} onClick={submit}>
					{t(
						automatic
							? "pages.swarms.rounds.startAuto"
							: finished
								? "pages.swarms.rounds.apply"
								: "pages.swarms.rounds.startManual",
					)}
				</Button>
			</Stack>
		</Fieldset>
	);
}

function withInputChecks(role: Role): Role {
	return {
		...role,
		requireReferences: role.requireReferences && !!role.sources?.length,
		checkFacts: role.checkFacts && !!role.facts?.length,
	};
}

function RoundEditor({
	state,
	session,
	factIdsByParticipant,
	send,
	disabled,
	onSaved,
}: Props & { session: Session; onSaved: () => void }) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const roster = state.participants.filter((member) => !member.retired && !member.parentId);
	const savedRoles = session.plan.roles.map(withInputChecks);
	const factsFor = (id: string) => session.facts?.filter((fact) => factIdsByParticipant?.[id]?.includes(fact.id)) ?? [];
	const availableRoles = (roles: Role[]) =>
		roles
			.filter((role) => roster.some((member) => member.id === role.participantId))
			.map((role) => {
				const allowed = (sender: string) =>
					roster.some((member) => member.id === sender) && canReceive(state, sender, role.participantId);
				const sources = role.sources?.filter((id) =>
					session.sources?.some((item) => item.id === id && !item.stale && item.audience?.includes(role.participantId)),
				);
				const choices = factsFor(role.participantId);
				const facts = role.facts?.filter((id) => choices.some((item) => item.id === id));
				return withInputChecks({
					...role,
					from: role.from?.filter(allowed),
					previous: role.previous?.filter(allowed),
					sources,
					facts,
				});
			});
	const [draft, setRoles] = useState<Role[]>(savedRoles);
	const roles = availableRoles(draft);
	const finished = !state.tasks.some(unfinished);
	const started =
		!!state.effects?.length ||
		state.tasks.some((task) => task.attempts || task.effectId || task.waitFor || task.route || task.childRequest);
	const locked = disabled || (!finished && started);
	const pending =
		state.tasks.some((task) => task.childRequest === "Pending" || task.childRequest === "Offered") ||
		state.effects?.some((effect) => ["Proposed", "Approved", "Dispatching", "Indeterminate"].includes(effect.status ?? "")) ||
		state.promotions?.some((item) => item.status === "Dispatching" || item.status === "Indeterminate");
	const availablePlan = JSON.stringify(availableRoles(savedRoles));
	const currentPlan = JSON.stringify(roles);
	const missing = availablePlan !== JSON.stringify(savedRoles) || currentPlan !== JSON.stringify(draft);
	const changed = currentPlan !== availablePlan;
	const endRound = async () => {
		if (
			await confirm({
				title: t("pages.swarms.rounds.end"),
				description: t("pages.swarms.rounds.endHint"),
				confirmationText: t("pages.swarms.rounds.end"),
				cancellationText: t("pages.swarms.keep"),
			})
		) {
			send({ action: "EndRound" });
		}
	};
	const change = (key: string, patch: Partial<Role>) =>
		setRoles((current) => current.map((role) => (role.participantId === key ? withInputChecks({ ...role, ...patch }) : role)));
	const select = (ids: string[]) =>
		setRoles(
			ids.flatMap((id, index) => {
				const member = roster.find((item) => item.id === id);
				if (!member) {
					return [];
				}
				const current = roles.find((item) => item.participantId === id);
				return [
					{
						participantId: id,
						instruction: member.objective,
						...current,
						from: current?.from?.filter((source) => ids.indexOf(source) >= 0 && ids.indexOf(source) < index) ?? [],
					},
				];
			}),
		);
	return (
		<Stack>
			<RunControls
				state={state}
				session={session}
				send={send}
				disabled={disabled}
				finished={finished}
				started={started}
				changed={changed}
				missing={missing}
			/>
			{!finished && started && !state.tasks.some((task) => task.maintenance) && (
				<>
					{pending && <Text size="sm">{t("pages.swarms.rounds.pending")}</Text>}
					<Button color="red" variant="subtle" disabled={disabled || pending} onClick={endRound}>
						{t("pages.swarms.rounds.end")}
					</Button>
				</>
			)}
			<Fieldset legend={t("pages.swarms.rounds.plan")}>
				<Stack>
					<Text size="sm" c="dimmed">
						{t("pages.swarms.rounds.planHint")}
					</Text>
					{missing && <Alert color="orange">{t("pages.swarms.rounds.missing")}</Alert>}
					<MultiSelect
						label={t("pages.swarms.rounds.team")}
						disabled={locked}
						data={roster.map((item) => ({ value: item.id, label: item.label }))}
						value={roles.map((item) => item.participantId)}
						onChange={select}
					/>
					{roles.map((role, index) => {
						const id = role.participantId;
						const available = roster
							.filter((item) => canReceive(state, item.id, id))
							.map((item) => ({ value: item.id, label: item.label }));
						const earlier = available.filter((item) => roles.slice(0, index).some((other) => other.participantId === item.value));
						return (
							<Fieldset key={id} legend={labelOf(state, id)}>
								<Stack gap="xs">
									<Textarea
										label={t("pages.swarms.rounds.instruction")}
										disabled={locked}
										maxLength={1500}
										value={role.instruction}
										onChange={(event) => change(id, { instruction: event.currentTarget.value })}
									/>
									<SimpleGrid cols={{ base: 1, sm: 2 }}>
										<MultiSelect
											label={t("pages.swarms.rounds.earlier")}
											disabled={locked || earlier.length === 0}
											data={earlier}
											maxValues={4 - (role.previous?.length ?? 0)}
											value={role.from ?? []}
											onChange={(from) => change(id, { from })}
										/>
										<MultiSelect
											label={t("pages.swarms.rounds.previous")}
											disabled={locked || available.length === 0}
											data={available}
											maxValues={4 - (role.from?.length ?? 0)}
											value={role.previous ?? []}
											onChange={(previous) => change(id, { previous })}
										/>
									</SimpleGrid>
									{(session.sources?.length ?? 0) > 0 && (
										<>
											<MultiSelect
												label={t("pages.swarms.documents.selected")}
												description={t("pages.swarms.documents.selectionHint")}
												disabled={locked}
												maxValues={8}
												data={
													session.sources
														?.filter((source) => !source.stale && source.audience?.includes(id))
														.map((source) => ({ value: source.id, label: `${source.name} · ${source.id.slice(0, 8)}` })) ?? []
												}
												value={role.sources ?? []}
												onChange={(sources) => change(id, { sources })}
											/>
											<Checkbox
												label={t("pages.swarms.documents.require")}
												disabled={locked || (role.sources?.length ?? 0) === 0}
												checked={role.requireReferences ?? false}
												onChange={(event) => change(id, { requireReferences: event.currentTarget.checked })}
											/>
										</>
									)}
									{(session.facts?.length ?? 0) > 0 && (
										<>
											<MultiSelect
												label={t("pages.swarms.facts.selected")}
												description={t("pages.swarms.facts.selectedHint")}
												disabled={locked}
												maxValues={16}
												data={factsFor(id).map((fact) => ({
													value: fact.id,
													label: `${fact.kind}.${fact.key} · v${fact.version}`,
												}))}
												value={role.facts ?? []}
												onChange={(facts) => change(id, { facts })}
											/>
											<Checkbox
												label={t("pages.swarms.facts.check")}
												disabled={locked || !role.facts?.length}
												checked={role.checkFacts ?? false}
												onChange={(event) => change(id, { checkFacts: event.currentTarget.checked })}
											/>
										</>
									)}
									<FieldWithInfo label={t("pages.swarms.memory.mode")} text={t("pages.swarms.memory.modeHint")}>
										<Select
											label={t("pages.swarms.memory.mode")}
											allowDeselect={false}
											disabled={locked || role.independent}
											data={[
												{ value: "Auto", label: t("pages.swarms.memory.auto") },
												{ value: "Manual", label: t("pages.swarms.memory.manual") },
												{ value: "Off", label: t("pages.swarms.memory.off") },
											]}
											value={role.independent ? "Off" : (role.compaction ?? "Auto")}
											onChange={(value) => value && change(id, { compaction: value })}
										/>
									</FieldWithInfo>
									<Checkbox
										label={t("pages.swarms.rounds.independent")}
										description={t("pages.swarms.rounds.independentHint")}
										checked={role.independent ?? false}
										disabled={locked}
										onChange={(event) =>
											change(id, {
												independent: event.currentTarget.checked,
												compaction: event.currentTarget.checked ? "Off" : "Auto",
											})
										}
									/>
								</Stack>
							</Fieldset>
						);
					})}
					<Button
						disabled={locked || pending || roles.length === 0 || roles.some((item) => !item.instruction.trim())}
						onClick={() => send({ action: finished ? "NextRound" : "PlanRound", plan: { roles } }, onSaved)}
					>
						{t(finished ? "pages.swarms.rounds.next" : "pages.swarms.rounds.save")}
					</Button>
				</Stack>
			</Fieldset>
		</Stack>
	);
}

export function RoundHistory({
	workspaceId,
	state,
	version,
	send,
	busy,
	stale,
}: {
	workspaceId: string;
	state: SwarmState;
	version: number;
	send: SendCommand;
	busy: boolean;
	stale: boolean;
}) {
	const { t } = useTranslation();
	const latest = BigInt(state.session?.round ?? "1") - 1n;
	const [selected, setSelected] = useState<bigint>();
	const ordinal = selected ?? latest;
	const round = useSwarmRound(workspaceId, state, stale ? 0n : ordinal, version);
	const page = stale || round.isError ? undefined : round.data;
	if (latest < 1) {
		return <Text>{t("pages.swarms.rounds.noHistory")}</Text>;
	}
	return (
		<Stack>
			<Group justify="space-between">
				<Button variant="default" disabled={ordinal <= 1} onClick={() => setSelected(ordinal - 1n)}>
					{t("pages.swarms.rounds.olderRound")}
				</Button>
				<Text>{t("pages.swarms.rounds.ordinal", { number: ordinal.toString() })}</Text>
				<Button variant="default" disabled={ordinal >= latest} onClick={() => setSelected(ordinal + 1n)}>
					{t("pages.swarms.rounds.newerRound")}
				</Button>
			</Group>
			{round.isError && <InlineErrorAlert message={apiErrorMessage(round.error, t("pages.swarms.loadFailed"))} />}
			<RoundWarnings state={state} warnings={page?.warnings} labels={page?.labels} />
			{page && (
				<SwarmBoard
					key={ordinal}
					workspaceId={workspaceId}
					state={{ ...state, tasks: page.tasks }}
					restricted={page.restrictedRevisions}
					archive={{ send, busy }}
					labels={page.labels}
				/>
			)}
		</Stack>
	);
}
