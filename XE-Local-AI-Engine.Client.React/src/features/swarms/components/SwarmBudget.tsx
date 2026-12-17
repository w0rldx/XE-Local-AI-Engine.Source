import { Button, Fieldset, NumberInput, SimpleGrid, Stack, Text } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import { FieldWithInfo } from "@/core/ui/components/FieldInfo/FieldInfo";
import type { SendCommand, SwarmState } from "@/features/swarms/models/SwarmModels";

type Budget = NonNullable<SwarmState["budget"]>;

interface BudgetProps {
	label: string;
	value?: Budget | null;
	inherited?: Budget;
	disabled?: boolean;
	onChange: (value: Budget | undefined) => void;
}

export function BudgetFields({ label, value, inherited, disabled, onChange }: BudgetProps) {
	const { t } = useTranslation();
	const fields = [
		{
			key: "contextTokens",
			name: t("pages.swarms.budget.context"),
			help: t("pages.swarms.budget.contextHelp"),
			min: 512,
			max: 131072,
			fallback: t("pages.swarms.budget.model"),
		},
		{
			key: "maxOutputTokens",
			name: t("pages.swarms.budget.reply"),
			help: t("pages.swarms.budget.replyHelp"),
			min: 1,
			max: 131072,
			fallback: "2048",
		},
		{
			key: "timeoutSeconds",
			name: t("pages.swarms.budget.timeout"),
			help: t("pages.swarms.budget.timeoutHelp"),
			min: 5,
			max: 3600,
			fallback: "300",
		},
	] as const;
	return (
		<SimpleGrid cols={{ base: 1, sm: 3 }} spacing="xs">
			{fields.map(({ key, name, help, min, max, fallback }) => (
				<FieldWithInfo key={key} label={name} text={help}>
					<NumberInput
						label={name}
						aria-label={`${label} · ${name}`}
						disabled={disabled}
						allowDecimal={false}
						allowNegative={false}
						min={min}
						max={max}
						value={value?.[key] ?? ""}
						placeholder={String(inherited?.[key] ?? fallback)}
						onChange={(number) => {
							const next = { ...value, [key]: number === "" ? undefined : Number(number) };
							onChange(Object.values(next).some((item) => item != null) ? next : undefined);
						}}
					/>
				</FieldWithInfo>
			))}
		</SimpleGrid>
	);
}

export function RoundBudget({ state, disabled, send }: { state: SwarmState; disabled: boolean; send: SendCommand }) {
	const { t } = useTranslation();
	const [defaults, setDefaults] = useState(state.roundBudget?.defaults);
	const [overrides, setOverrides] = useState(() => state.roundBudget?.participants ?? []);
	const label = t("pages.swarms.budget.round");
	return (
		<Stack>
			<Text size="sm" c="dimmed">
				{t("pages.swarms.budget.help")}
			</Text>
			<Fieldset legend={label}>
				<BudgetFields
					label={label}
					disabled={disabled}
					value={defaults}
					inherited={state.budget ?? undefined}
					onChange={setDefaults}
				/>
			</Fieldset>
			{state.participants
				.filter((member) => !member.retired)
				.map((member) => (
					<Fieldset key={member.id} legend={member.label}>
						<BudgetFields
							label={member.label}
							disabled={disabled}
							value={overrides.find((item) => item.participantId === member.id)?.budget}
							inherited={{
								contextTokens: defaults?.contextTokens ?? member.budget?.contextTokens ?? state.budget?.contextTokens,
								maxOutputTokens: defaults?.maxOutputTokens ?? member.budget?.maxOutputTokens ?? state.budget?.maxOutputTokens,
								timeoutSeconds: defaults?.timeoutSeconds ?? member.budget?.timeoutSeconds ?? state.budget?.timeoutSeconds,
							}}
							onChange={(budget) =>
								setOverrides((current) => {
									const rest = current.filter((entry) => entry.participantId !== member.id);
									return budget ? [...rest, { participantId: member.id, budget }] : rest;
								})
							}
						/>
					</Fieldset>
				))}
			<Button
				disabled={disabled}
				onClick={() =>
					send({
						action: "Budget",
						roundBudget: {
							defaults,
							participants: overrides.filter((item) =>
								state.participants.some((member) => member.id === item.participantId && !member.retired),
							),
						},
					})
				}
			>
				{t("pages.swarms.budget.apply")}
			</Button>
		</Stack>
	);
}
