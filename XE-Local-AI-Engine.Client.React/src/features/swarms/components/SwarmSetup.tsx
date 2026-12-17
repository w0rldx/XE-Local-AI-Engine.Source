import {
	Alert,
	Button,
	Card,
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
	Title,
} from "@mantine/core";
import { IconPlus } from "@tabler/icons-react";
import { useRef, useState } from "react";
import { useTranslation } from "react-i18next";

import { agentReasoningEfforts } from "@/core/agents/models/AgentDefinitionModels";
import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { FieldWithInfo } from "@/core/ui/components/FieldInfo/FieldInfo";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { BudgetFields } from "@/features/swarms/components/SwarmBudget";
import { SwarmTemplates } from "@/features/swarms/components/SwarmTemplates";
import { useSwarmOptions } from "@/features/swarms/hooks/useSwarmOptions";
import {
	type Member,
	removeMember,
	rosterSchema,
	type Template,
	templateMembers,
} from "@/features/swarms/models/SwarmSetupModel";
import { useCreateSwarm } from "@/features/swarms/queries/useSwarms";

function participant(label = "", objective = "", readFrom: number[] = []): Member {
	return { key: crypto.randomUUID(), definitionId: "", label, objective, readFrom, reasoningEffort: null };
}

export function SwarmSetup({ onCreated }: { onCreated: (id: string) => void }) {
	const { t } = useTranslation();
	const { models, definitions, options, choices, agentsFor } = useSwarmOptions();
	const create = useCreateSwarm();
	const { confirm } = useConfirm();
	const [showTemplates, setShowTemplates] = useState(false);
	const [template, setTemplate] = useState<Template | null>(null);
	const [staleDefinitions, setStaleDefinitions] = useState(false);
	const [model, setModel] = useState("");
	const [title, setTitle] = useState("");
	const [budget, setBudget] = useState<Member["budget"]>();
	const [assignment, setAssignment] = useState("");
	const [continueRounds, setContinueRounds] = useState(false);
	const [members, setMembers] = useState(() => [
		participant(t("pages.swarms.author"), t("pages.swarms.draft")),
		participant(t("pages.swarms.reviewer"), t("pages.swarms.review"), [0]),
		participant(t("pages.swarms.editor"), t("pages.swarms.edit"), [0, 1]),
	]);
	const [invalid, setInvalid] = useState(false);
	const last = useRef<{ key: string; operationId: string } | null>(null);
	const agents = agentsFor(model);
	const selected = options.find((option) => option.value === model);
	const effortsFor = (option: typeof selected): string[] =>
		option?.isReasoningModel && option.isReasoningEffortCapable !== false
			? agentReasoningEfforts.filter((effort) => effort !== "auto")
			: ["none", "on"];
	const compatible = (member: Member, profile: string) => {
		const allowed = effortsFor(options.find((option) => option.value === profile));
		return {
			...member,
			definitionId: agentsFor(profile).some((agent) => agent.id === member.definitionId) ? member.definitionId : "",
			reasoningEffort: member.reasoningEffort && allowed.includes(member.reasoningEffort) ? member.reasoningEffort : null,
		};
	};
	const selectModel = (value: string | null) => {
		const profile = value ?? "";
		setModel(profile);
		setMembers((current) => current.map((member) => (member.model ? member : compatible(member, profile))));
	};
	const patch = (key: string, updates: Partial<Member>) => {
		setMembers((current) => current.map((member) => (member.key === key ? { ...member, ...updates } : member)));
	};
	const openTemplate = (entry: Template) => {
		const roster = templateMembers(entry, definitions.data ?? []);
		setTemplate(entry);
		setStaleDefinitions(roster.some((member, index) => entry.setup.roles[index]?.definitionId && !member.definitionId));
		setModel("");
		setTitle("");
		setAssignment("");
		setBudget(entry.setup.budget ?? undefined);
		setContinueRounds(true);
		setMembers(roster);
		setInvalid(false);
		create.reset();
		last.current = null;
	};
	const submit = async () => {
		const parsed = rosterSchema.safeParse({ title, assignment, model, budget, participants: members });
		if (
			!parsed.success ||
			!selected ||
			members.some(
				(member) =>
					(template &&
						(!member.definitionVersion ||
							member.definitionVersion !== definitions.data?.find((item) => item.id === member.definitionId)?.version)) ||
					!options.some((item) => item.value === (member.model ?? model)) ||
					!agentsFor(member.model ?? model).some((agent) => agent.id === member.definitionId),
			)
		) {
			setInvalid(true);
			return;
		}
		setInvalid(false);
		if (
			template &&
			!(await confirm({
				title: t("pages.swarms.templates.approve"),
				description: t("pages.swarms.templates.connections", {
					team: members
						.map((member) =>
							t("pages.swarms.templates.link", {
								role: member.label,
								from: member.readFrom.map((index) => members[index]?.label).join(", ") || t("pages.swarms.templates.none"),
							}),
						)
						.join(" · "),
				}),
				confirmationText: t("pages.swarms.create"),
				cancellationText: t("pages.swarms.keep"),
			}))
		) {
			return;
		}
		// If a response was lost, replaying the unchanged form must return the original workspace.
		const setup = {
			...parsed.data,
			continueRounds: template ? true : continueRounds || undefined,
			...(template ? { template: { id: template.id, version: template.version, rosterConfirmed: true } } : {}),
			participants: parsed.data.participants.map((member) => ({
				...member,
				definitionVersion: definitions.data?.find((item) => item.id === member.definitionId)?.version,
			})),
		};
		const key = JSON.stringify(setup);
		if (last.current?.key !== key) {
			last.current = { key, operationId: crypto.randomUUID() };
		}
		create.mutate(
			{ body: { ...setup, operationId: last.current.operationId } },
			{
				onSuccess: (receipt) => onCreated(receipt.workspaceId),
			},
		);
	};

	return (
		<form
			onSubmit={(event) => {
				event.preventDefault();
				submit();
			}}
		>
			<Stack>
				<Card withBorder={true}>
					<Stack>
						<Title order={2} size="h3">
							{t("pages.swarms.new")}
						</Title>
						<Text size="sm" c="dimmed">
							{t("pages.swarms.setupHint")}
						</Text>
						<Group>
							<Button variant="light" onClick={() => setShowTemplates((show) => !show)} aria-expanded={showTemplates}>
								{t("pages.swarms.templates.title")}
							</Button>
							{template && (
								<>
									<Text size="sm">
										{template.setup.name} · v{template.version}
									</Text>
									<Button
										variant="subtle"
										onClick={() => {
											setTemplate(null);
											setStaleDefinitions(false);
										}}
									>
										{t("pages.swarms.templates.detach")}
									</Button>
								</>
							)}
						</Group>
						{showTemplates && (
							<SwarmTemplates members={members} budget={budget} loaded={template} setLoaded={setTemplate} open={openTemplate} />
						)}
						{template && staleDefinitions && <Alert color="orange">{t("pages.swarms.templates.stale")}</Alert>}
						<FieldWithInfo label={t("pages.swarms.rounds.create")} text={t("pages.swarms.rounds.createHint")}>
							<Checkbox
								label={t("pages.swarms.rounds.create")}
								checked={Boolean(template) || continueRounds}
								disabled={Boolean(template)}
								onChange={(event) => setContinueRounds(event.currentTarget.checked)}
							/>
						</FieldWithInfo>
						{(models.isError || definitions.isError) && (
							<InlineErrorAlert message={apiErrorMessage(models.error ?? definitions.error, t("pages.swarms.loadFailed"))} />
						)}
						<SimpleGrid cols={{ base: 1, sm: 2 }}>
							<TextInput
								label={t("pages.swarms.name")}
								required={true}
								maxLength={100}
								value={title}
								onChange={(event) => setTitle(event.currentTarget.value)}
							/>
							<FieldWithInfo label={t("pages.swarms.model")} text={t("pages.swarms.modelHelp")}>
								<Select
									label={t("pages.swarms.model")}
									required={true}
									searchable={true}
									data={choices}
									disabled={models.isPending}
									value={model || null}
									allowDeselect={false}
									onChange={selectModel}
								/>
							</FieldWithInfo>
						</SimpleGrid>
						{models.isSuccess && options.length === 0 && <Alert color="orange">{t("pages.swarms.noModel")}</Alert>}
						<Textarea
							label={t("pages.swarms.assignment")}
							required={true}
							autosize={true}
							minRows={2}
							maxRows={8}
							maxLength={4000}
							value={assignment}
							onChange={(event) => setAssignment(event.currentTarget.value)}
						/>
						<details>
							<summary>{t("pages.swarms.budget.workspace")}</summary>
							<BudgetFields label={t("pages.swarms.budget.workspace")} value={budget} onChange={setBudget} />
						</details>
					</Stack>
				</Card>
				<Group justify="space-between">
					<Title order={2} size="h3">
						{t("pages.swarms.roster", { size: members.length })}
					</Title>
					<Button
						variant="light"
						leftSection={<IconPlus size={16} />}
						disabled={members.length >= 8}
						onClick={() => setMembers([...members, participant()])}
					>
						{t("pages.swarms.add")}
					</Button>
				</Group>
				{model && definitions.isSuccess && agents.length === 0 && <Alert color="orange">{t("pages.swarms.noAgent")}</Alert>}
				<SimpleGrid cols={{ base: 1, sm: 2, lg: 3 }}>
					{members.map((member, index) => (
						<Fieldset legend={t("pages.swarms.participant", { number: index + 1 })} key={member.key} miw={0}>
							<Stack gap="sm">
								<TextInput
									label={t("pages.swarms.label")}
									required={true}
									maxLength={60}
									value={member.label}
									onChange={(event) => patch(member.key, { label: event.currentTarget.value })}
								/>
								<Select
									label={t("pages.swarms.routing.override")}
									aria-label={t("pages.swarms.routing.overrideNamed", { name: member.label || String(index + 1) })}
									value={member.model ?? null}
									placeholder={choices.find((item) => item.value === model)?.label}
									disabled={!model}
									clearable={true}
									searchable={true}
									data={choices}
									onChange={(value) => patch(member.key, { ...compatible(member, value ?? model), model: value })}
								/>
								<FieldWithInfo label={t("pages.swarms.definition")} text={t("pages.swarms.definitionHelp")}>
									<Select
										label={t("pages.swarms.definition")}
										aria-label={`${t("pages.swarms.definition")} · ${member.label || t("pages.swarms.participant", { number: index + 1 })}`}
										required={true}
										disabled={!model || definitions.isPending}
										searchable={true}
										allowDeselect={false}
										data={agentsFor(member.model ?? model).map(({ id, name }) => ({ value: id, label: name }))}
										value={member.definitionId || null}
										onChange={(value) =>
											patch(member.key, {
												definitionId: value ?? "",
												definitionVersion: definitions.data?.find((item) => item.id === value)?.version ?? undefined,
											})
										}
									/>
								</FieldWithInfo>
								<Textarea
									label={t("pages.swarms.objective")}
									autosize={true}
									minRows={3}
									maxRows={6}
									required={true}
									maxLength={1500}
									value={member.objective}
									onChange={(event) => patch(member.key, { objective: event.currentTarget.value })}
								/>
								<FieldWithInfo label={t("pages.agents.form.reasoningEffort.label")} text={t("pages.swarms.effortHelp")}>
									<Select
										label={t("pages.agents.form.reasoningEffort.label")}
										disabled={!selected}
										allowDeselect={false}
										value={member.reasoningEffort ?? "inherit"}
										data={[
											{ value: "inherit", label: t("pages.swarms.inherit") },
											...effortsFor(options.find((item) => item.value === (member.model ?? model))).map((value) => ({
												value,
												label:
													value === "on" ? t("pages.swarms.on") : t(`pages.agents.form.reasoningEffort.options.${value}`, value),
											})),
										]}
										onChange={(value) => patch(member.key, { reasoningEffort: value === "inherit" ? null : value })}
									/>
								</FieldWithInfo>
								{index > 0 && (
									<FieldWithInfo label={t("pages.swarms.sources")} text={t("pages.swarms.sourcesHelp")}>
										<MultiSelect
											label={t("pages.swarms.sources")}
											maxValues={4}
											data={members.slice(0, index).map((prior, position) => ({
												value: String(position),
												label: prior.label || t("pages.swarms.participant", { number: position + 1 }),
											}))}
											value={member.readFrom.map(String)}
											onChange={(values) => patch(member.key, { readFrom: values.map(Number) })}
										/>
									</FieldWithInfo>
								)}
								{(showTemplates || template) && (
									<Stack gap="xs">
										<Checkbox
											label={t("pages.swarms.templates.documentSlot")}
											description={t("pages.swarms.templates.slotHint")}
											checked={member.needsDocuments ?? false}
											onChange={(event) => patch(member.key, { needsDocuments: event.currentTarget.checked })}
										/>
										<Checkbox
											label={t("pages.swarms.templates.factSlot")}
											checked={member.needsFacts ?? false}
											onChange={(event) => patch(member.key, { needsFacts: event.currentTarget.checked })}
										/>
									</Stack>
								)}
								<details>
									<summary>{t("pages.swarms.budget.role")}</summary>
									<BudgetFields
										label={member.label || String(index + 1)}
										value={member.budget}
										inherited={budget}
										onChange={(value) => patch(member.key, { budget: value })}
									/>
								</details>
								{members.length > 1 && (
									<Button variant="subtle" color="red" size="xs" onClick={() => setMembers(removeMember(members, index))}>
										{t("pages.swarms.remove", { number: index + 1 })}
									</Button>
								)}
							</Stack>
						</Fieldset>
					))}
				</SimpleGrid>
				{invalid && <InlineErrorAlert message={t("pages.swarms.invalid")} />}
				{create.isError && <InlineErrorAlert message={apiErrorMessage(create.error, t("pages.swarms.createFailed"))} />}
				<Group justify="flex-end">
					<Text size="sm" c="dimmed">
						{t("pages.swarms.pausedHint")}
					</Text>
					<Button type="submit" loading={create.isPending}>
						{t("pages.swarms.create")}
					</Button>
				</Group>
			</Stack>
		</form>
	);
}
