import { ActionIcon, Button, Flex, Group, SegmentedControl, Select, Stack, Text, TextInput } from "@mantine/core";
import { IconPlus, IconTrash } from "@tabler/icons-react";
import type { Dispatch } from "react";
import { useMemo } from "react";
import { useTranslation } from "react-i18next";

import type { ReasoningEffort } from "@/core/models/ReasoningEffort";
import {
	type ExternalProviderFormAction,
	type ExternalProviderModelFlag,
	nextExternalRowId,
} from "@/features/cloud-providers/external/models/ExternalProviderFormState";
import {
	type ExternalProviderApiSurface,
	type ExternalProviderFormErrors,
	type ExternalProviderFormValues,
	externalProviderApiSurfaces,
	externalReasoningEfforts,
} from "@/features/cloud-providers/external/models/ExternalProviderModel";

type CapabilityAnswer = "yes" | "no" | "unknown";

function toAnswer(value: boolean | null): CapabilityAnswer {
	return value === null ? "unknown" : value ? "yes" : "no";
}

function fromAnswer(answer: string): boolean | null {
	return answer === "yes" ? true : answer === "no" ? false : null;
}

interface ExternalProviderModelFieldsProps {
	readonly values: ExternalProviderFormValues;
	readonly errors: ExternalProviderFormErrors;
	readonly modelRowIds: readonly string[];
	readonly dispatch: Dispatch<ExternalProviderFormAction>;
}

export function ExternalProviderModelFields({ values, errors, modelRowIds, dispatch }: ExternalProviderModelFieldsProps) {
	const { t } = useTranslation();

	const effortData = useMemo(
		() => [
			{ value: "", label: t("pages.externalProviders.models.effortUnset", "Server default") },
			...externalReasoningEfforts.map((effort) => ({
				value: effort,
				label: t(`pages.externalProviders.models.effortOptions.${effort}`, effort),
			})),
		],
		[t],
	);

	const surfaceData = useMemo(
		() =>
			externalProviderApiSurfaces.map((surface) => ({
				value: surface,
				label: t(`pages.externalProviders.models.apiSurfaceOptions.${surface}`, surface),
			})),
		[t],
	);

	const answerData = useMemo(
		() => [
			{ value: "yes", label: t("pages.externalProviders.models.answerYes", "Yes") },
			{ value: "no", label: t("pages.externalProviders.models.answerNo", "No") },
			{ value: "unknown", label: t("pages.externalProviders.models.answerUnknown", "Unknown") },
		],
		[t],
	);

	return (
		<Stack gap={6}>
			<Text size="sm" fw={500}>
				{t("pages.externalProviders.models.title", "Models")}
			</Text>
			<Text size="xs" c="dimmed">
				{t("pages.externalProviders.models.description")}
			</Text>

			{values.models.map((model, index) => {
				const templateControls = model.apiSurface === "ChatCompletions";
				const effortEnabled = model.supportsReasoning === true && model.supportsReasoningEffort === true;
				const samplingInput = (
					field: "temperature" | "topP" | "topK" | "presencePenalty",
					testId: string,
					label: string,
					placeholder: string,
				) => (
					<TextInput
						size="xs"
						style={{ width: "8rem" }}
						inputMode={field === "topK" ? "numeric" : "decimal"}
						data-testid={`external-provider-model-${testId}-${index}`}
						label={label}
						placeholder={placeholder}
						value={model[field]}
						onChange={(event) => {
							const value = event.currentTarget.value;
							dispatch({ type: "setModelField", index, field, value });
						}}
						onBlur={() => dispatch({ type: "touchField", field: "models" })}
					/>
				);
				const capability = (flag: ExternalProviderModelFlag, testId: string, label: string, disabled = false) => (
					<Stack gap={2}>
						<Text size="xs" id={`external-provider-model-${testId}-${index}-label`}>
							{label}
						</Text>
						<SegmentedControl
							size="xs"
							disabled={disabled}
							data-testid={`external-provider-model-${testId}-${index}`}
							aria-labelledby={`external-provider-model-${testId}-${index}-label`}
							data={answerData}
							value={toAnswer(model[flag])}
							onChange={(answer) => dispatch({ type: "setModelFlag", index, flag, value: fromAnswer(answer) })}
						/>
					</Stack>
				);
				return (
					<Stack key={modelRowIds[index]} gap={6} data-testid={`external-provider-model-${index}`}>
						<Group align="flex-end" gap="xs" wrap="nowrap">
							<Flex
								direction={{ base: "column", sm: "row" }}
								gap="xs"
								align={{ base: "stretch", sm: "flex-end" }}
								style={{ flex: "1 1 auto", minWidth: 0 }}
							>
								<TextInput
									style={{ flex: "1 1 auto", minWidth: 0 }}
									aria-label={t("pages.externalProviders.models.wireIdLabel", "Backing model id")}
									label={index === 0 ? t("pages.externalProviders.models.wireIdLabel", "Backing model id") : undefined}
									placeholder={t("pages.externalProviders.models.wireIdPlaceholder", "unsloth/Qwen3-27B-GGUF")}
									value={model.wireId}
									onChange={(event) => {
										const value = event.currentTarget.value;
										dispatch({ type: "setModelField", index, field: "wireId", value });
									}}
									onBlur={() => dispatch({ type: "touchField", field: "models" })}
								/>
								<TextInput
									style={{ flex: "1 1 auto", minWidth: 0 }}
									aria-label={t("pages.externalProviders.models.displayNameLabel", "Display name (optional)")}
									label={
										index === 0 ? t("pages.externalProviders.models.displayNameLabel", "Display name (optional)") : undefined
									}
									placeholder={t("pages.externalProviders.models.displayNamePlaceholder", "Qwen3 27B")}
									value={model.displayName}
									onChange={(event) => {
										const value = event.currentTarget.value;
										dispatch({ type: "setModelField", index, field: "displayName", value });
									}}
								/>
								<TextInput
									style={{ flex: "0 1 10rem", minWidth: 0 }}
									inputMode="numeric"
									aria-label={t("pages.externalProviders.models.contextLengthLabel", "Context length")}
									label={index === 0 ? t("pages.externalProviders.models.contextLengthLabel", "Context length") : undefined}
									placeholder={t("pages.externalProviders.models.contextLengthPlaceholder", "32768")}
									value={model.contextLength}
									onChange={(event) => {
										const value = event.currentTarget.value;
										dispatch({ type: "setModelField", index, field: "contextLength", value });
									}}
									onBlur={() => dispatch({ type: "touchField", field: "models" })}
								/>
							</Flex>
							<ActionIcon
								variant="subtle"
								color="red"
								size="lg"
								data-testid={`external-provider-remove-model-${index}`}
								aria-label={t("pages.externalProviders.models.removeModel", "Remove model")}
								onClick={() => dispatch({ type: "removeModel", index, replacementRowId: nextExternalRowId("external-model") })}
							>
								<IconTrash size={16} />
							</ActionIcon>
						</Group>

						<Group gap="md" wrap="wrap" align="flex-end">
							{capability("supportsTools", "tools", t("pages.externalProviders.models.supportsTools", "Tools"))}
							{capability("supportsVision", "vision", t("pages.externalProviders.models.supportsVision", "Vision"))}
							{capability("supportsReasoning", "reasoning", t("pages.externalProviders.models.supportsReasoning", "Reasoning"))}
							{capability(
								"supportsReasoningEffort",
								"effort",
								t("pages.externalProviders.models.supportsReasoningEffort", "Reasoning effort"),
								model.supportsReasoning !== true,
							)}
							<Select
								size="xs"
								style={{ width: "12rem" }}
								disabled={!effortEnabled}
								data-testid={`external-provider-model-default-effort-${index}`}
								aria-label={t("pages.externalProviders.models.defaultEffortLabel", "Default reasoning effort")}
								data={effortData}
								value={model.defaultReasoningEffort}
								onChange={(value) => dispatch({ type: "setModelEffort", index, value: (value ?? "") as ReasoningEffort | "" })}
							/>
							{capability(
								"thinkingSwitch",
								"thinking-switch",
								t("pages.externalProviders.models.thinkingSwitch", "Thinking switch"),
								!templateControls || model.supportsReasoning !== true,
							)}
							{capability(
								"thinkingBudget",
								"thinking-budget",
								t("pages.externalProviders.models.thinkingBudget", "Thinking budget"),
								!templateControls || model.thinkingSwitch !== true,
							)}
							<Select
								size="xs"
								style={{ width: "12rem" }}
								allowDeselect={false}
								data-testid={`external-provider-model-api-surface-${index}`}
								aria-label={t("pages.externalProviders.models.apiSurfaceLabel", "API surface")}
								data={surfaceData}
								value={model.apiSurface}
								onChange={(value) => {
									if (value !== null) {
										dispatch({ type: "setModelApiSurface", index, value: value as ExternalProviderApiSurface });
									}
								}}
							/>
						</Group>

						<Text size="xs" c="dimmed">
							{t("pages.externalProviders.models.thinkingHelp")}
						</Text>

						<Text size="xs" id={`external-provider-model-sampling-${index}-label`}>
							{t("pages.externalProviders.models.samplingTitle", "Default sampling (used only when a turn sets none)")}
						</Text>
						<Group
							gap="xs"
							wrap="wrap"
							align="flex-end"
							role="group"
							aria-labelledby={`external-provider-model-sampling-${index}-label`}
						>
							{samplingInput(
								"temperature",
								"temperature",
								t("pages.externalProviders.models.temperatureLabel", "Temperature"),
								t("pages.externalProviders.models.temperaturePlaceholder", "0 to 2"),
							)}
							{samplingInput(
								"topP",
								"top-p",
								t("pages.externalProviders.models.topPLabel", "Top P"),
								t("pages.externalProviders.models.topPPlaceholder", "above 0, up to 1"),
							)}
							{samplingInput(
								"topK",
								"top-k",
								t("pages.externalProviders.models.topKLabel", "Top K"),
								t("pages.externalProviders.models.topKPlaceholder", "1 or more"),
							)}
							{samplingInput(
								"presencePenalty",
								"presence-penalty",
								t("pages.externalProviders.models.presencePenaltyLabel", "Presence penalty"),
								t("pages.externalProviders.models.presencePenaltyPlaceholder", "-2 to 2"),
							)}
						</Group>

						<Text size="xs" c="dimmed">
							{t("pages.externalProviders.models.apiSurfaceHelp")}
						</Text>

						{/* The tool declaration is not scoped to chat. A model declared tool-capable joins the node's
						    tool-capable allow-list, which the Agents page reads too. */}
						<Text size="xs" c="dimmed">
							{t("pages.externalProviders.models.toolsHelp")}
						</Text>
					</Stack>
				);
			})}

			{errors.models ? (
				<Text size="xs" c="red" data-testid="external-provider-models-error">
					{errors.models}
				</Text>
			) : null}

			<Group>
				<Button
					variant="light"
					size="xs"
					leftSection={<IconPlus size={14} />}
					data-testid="external-provider-add-model"
					onClick={() => dispatch({ type: "addModel", rowId: nextExternalRowId("external-model") })}
				>
					{t("pages.externalProviders.models.addModel", "Add model")}
				</Button>
			</Group>
		</Stack>
	);
}
