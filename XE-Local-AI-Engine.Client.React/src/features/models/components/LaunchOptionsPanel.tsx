import { Alert, Button, Checkbox, Group, Loader, NumberInput, Select, Stack, Text } from "@mantine/core";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { type FormEvent, type ReactNode, useState } from "react";
import { useTranslation } from "react-i18next";

import { ApiError } from "@/core/api/errors/ApiError";
import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type {
	XeLocalAiEngineClientEndpointsRuntimesV1LaunchOptionFieldResponse as LaunchOptionField,
	XeLocalAiEngineClientEndpointsRuntimesV1LaunchOptionValueDto as LaunchOptionValue,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeModelOptionsResponse as RuntimeModelOptions,
} from "@/core/api/generated";
import {
	getRuntimeModelOptionsOptions,
	getRuntimeModelOptionsQueryKey,
	listLocalModelsQueryKey,
	listRuntimeModelsQueryKey,
	resetRuntimeModelOptionsMutation,
	setRuntimeModelOptionsMutation,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { STRATA_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { runtimeIdOf } from "@/core/models/RuntimeModelName";
import { FieldWithInfo } from "@/core/ui/components/FieldInfo/FieldInfo";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { toast } from "@/core/ui/notifications/Toast";

// A field's draft: the number input's raw value, the chosen choice(s), "true"/"false" for a switch; empty is automatic.
type Draft = Record<string, string | number | string[] | null>;

function toDraft(field: LaunchOptionField, value: LaunchOptionValue | undefined): Draft[string] {
	switch (field.kind) {
		case "WholeNumber":
			return value?.wholeNumber ?? "";
		case "DecimalNumber":
			return value?.decimalNumber ?? "";
		case "EnumSet":
			return value?.choices ?? [];
		case "Boolean":
			return value?.boolean == null ? null : String(value.boolean);
		default:
			return value?.choice ?? null;
	}
}

// The whole set the PUT replaces; an automatic field is left out. Ranges and choices are the server's to check.
function toValues(fields: readonly LaunchOptionField[], draft: Draft): Record<string, LaunchOptionValue> {
	const values: Record<string, LaunchOptionValue> = {};
	for (const field of fields) {
		const entry = draft[field.key];
		if (field.kind === "EnumSet") {
			values[field.key] = { choices: Array.isArray(entry) ? entry : [] };
		} else if (entry !== null && entry !== "" && entry !== undefined && !Array.isArray(entry)) {
			if (field.kind === "WholeNumber") {
				values[field.key] = { wholeNumber: Number(entry) };
			} else if (field.kind === "DecimalNumber") {
				values[field.key] = { decimalNumber: Number(entry) };
			} else if (field.kind === "Boolean") {
				values[field.key] = { boolean: entry === "true" };
			} else {
				values[field.key] = { choice: String(entry) };
			}
		}
	}
	return values;
}

// A refused set answers 400 with one error per option, named `values.<key>`; the field shows its own, and the form
// shows the rest (the whole set, or any other failure) in one alert.
function setErrors(error: unknown): { readonly byKey: Record<string, string>; readonly unkeyed: boolean } {
	const errors = error instanceof ApiError ? (error.apiProblemDetails as unknown as { errors?: unknown }).errors : undefined;
	const entries = Array.isArray(errors) ? (errors as { name?: unknown; reason?: unknown }[]) : [];
	const byKey: Record<string, string> = {};
	for (const entry of entries) {
		if (typeof entry.name === "string" && entry.name.startsWith("values.") && typeof entry.reason === "string") {
			byKey[entry.name.slice("values.".length)] = entry.reason;
		}
	}
	return { byKey, unkeyed: error != null && entries.length > Object.keys(byKey).length };
}

/** The typed launch options of one model, rendered from its runtime's schema; the node validates every set. */
export function LaunchOptionsPanel({ modelId }: { readonly modelId: string }) {
	const { t } = useTranslation();
	const options = useQuery(getRuntimeModelOptionsOptions({ query: { modelId } }));
	if (options.isPending) {
		return <Loader size="sm" />;
	}
	if (options.error) {
		return <InlineErrorAlert message={apiErrorMessage(options.error, t("pages.models.options.loadError"))} />;
	}
	// Remounted when the stored values change (a save or reset), so the draft starts from what the node holds.
	return <LaunchOptionsForm key={JSON.stringify(options.data.values)} modelId={modelId} options={options.data} />;
}

function LaunchOptionsForm({ modelId, options }: { readonly modelId: string; readonly options: RuntimeModelOptions }) {
	const { t, i18n } = useTranslation();
	const queryClient = useQueryClient();
	const [draft, setDraft] = useState<Draft>(() =>
		Object.fromEntries(options.fields.map((field) => [field.key, toDraft(field, options.values[field.key])])),
	);
	// Changing a launch option can invalidate model verification and remove the model from `GET models`.
	const writeBack = (data: RuntimeModelOptions): void => {
		queryClient.setQueryData(getRuntimeModelOptionsQueryKey({ query: { modelId } }), data);
		queryClient.invalidateQueries({ queryKey: listRuntimeModelsQueryKey() }).catch(() => undefined);
		queryClient.invalidateQueries({ queryKey: listLocalModelsQueryKey() }).catch(() => undefined);
	};
	const save = useMutation({
		...setRuntimeModelOptionsMutation(),
		onSuccess: (data) => {
			toast.success(t("pages.models.options.saved"));
			writeBack(data);
		},
	});
	const reset = useMutation({
		...resetRuntimeModelOptionsMutation(),
		onSuccess: (data) => {
			toast.success(t("pages.models.options.resetDone"));
			writeBack(data);
		},
		onError: (error) => toast.error(apiErrorMessage(error, t("pages.models.options.resetError"))),
	});
	const { byKey: errors, unkeyed } = setErrors(save.error);
	// Without per-option errors the failure is the server's whole message; with some, only the remaining reasons.
	const unkeyedMessage =
		save.error && (unkeyed || Object.keys(errors).length === 0)
			? apiErrorMessage(save.error, t("pages.models.options.saveError"))
			: null;
	const disabled = !options.editable || save.isPending || reset.isPending;
	const set = (key: string, value: Draft[string]): void => setDraft((current) => ({ ...current, [key]: value }));

	const onSubmit = (event: FormEvent): void => {
		event.preventDefault();
		save.mutate({ body: { modelId, values: toValues(options.fields, draft) } });
	};

	const label = (key: string): string => t(`pages.models.options.fields.${key}.label`, { defaultValue: key });
	const info = (key: string): string | undefined => {
		const infoKey = `pages.models.options.fields.${key}.info`;
		return i18n.exists(infoKey) ? t(infoKey) : undefined;
	};
	const automatic = t("pages.models.options.automatic");

	return (
		<form onSubmit={onSubmit}>
			<Stack gap="sm" data-testid="launch-options-form">
				{options.notices.map((notice) => (
					<Alert key={`${notice.key ?? ""}${notice.message}`} color="blue">
						{notice.message}
					</Alert>
				))}
				{options.warnings.map((warning) => (
					<Alert key={`${warning.key ?? ""}${warning.message}`} color="yellow">
						{warning.message}
					</Alert>
				))}
				{options.fields.length === 0 ? <Text c="dimmed">{t("pages.models.options.none")}</Text> : null}
				{!options.editable && options.fields.length > 0 ? (
					<Text size="sm" c="dimmed" data-testid="launch-options-read-only">
						{runtimeIdOf(modelId) === STRATA_RUNTIME_ID ? t("pages.models.strata.locked") : t("pages.models.options.readOnly")}
					</Text>
				) : null}
				{options.fields.map((field) => {
					const value = draft[field.key];
					const common = { label: label(field.key), error: errors[field.key], disabled };
					let input: ReactNode;
					if (field.kind === "WholeNumber" || field.kind === "DecimalNumber") {
						input = (
							<NumberInput
								{...common}
								value={typeof value === "number" || typeof value === "string" ? value : ""}
								onChange={(next) => set(field.key, next)}
								min={field.minimum ?? undefined}
								max={field.maximum ?? undefined}
								allowDecimal={field.kind === "DecimalNumber"}
								placeholder={field.nullable ? automatic : undefined}
							/>
						);
					} else if (field.kind === "EnumSet") {
						input = (
							<Checkbox.Group {...common} value={Array.isArray(value) ? value : []} onChange={(next) => set(field.key, next)}>
								<Group gap="md" mt={4}>
									{field.choices.map((choice) => (
										<Checkbox
											key={choice}
											value={choice}
											label={t(`pages.models.options.choices.${choice}`, { defaultValue: choice })}
											disabled={disabled}
										/>
									))}
								</Group>
							</Checkbox.Group>
						);
					} else {
						const choices =
							field.kind === "Boolean"
								? [
										{ value: "true", label: t("pages.models.options.on") },
										{ value: "false", label: t("pages.models.options.off") },
									]
								: field.choices.map((choice) => ({ value: choice, label: choice }));
						input = (
							<Select
								{...common}
								data={choices}
								value={typeof value === "string" ? value : null}
								onChange={(next) => set(field.key, next)}
								clearable={field.nullable}
								allowDeselect={field.nullable}
								placeholder={field.nullable ? automatic : undefined}
							/>
						);
					}
					return (
						<FieldWithInfo key={field.key} label={label(field.key)} text={info(field.key)}>
							{input}
						</FieldWithInfo>
					);
				})}
				{unkeyedMessage ? <InlineErrorAlert message={unkeyedMessage} /> : null}
				{options.editable && options.fields.length > 0 ? (
					<Group gap="sm">
						<Button type="submit" loading={save.isPending} disabled={disabled}>
							{t("pages.models.options.save")}
						</Button>
						<Button
							variant="subtle"
							loading={reset.isPending}
							disabled={disabled}
							onClick={() => reset.mutate({ query: { modelId } })}
						>
							{t("pages.models.options.reset")}
						</Button>
					</Group>
				) : null}
			</Stack>
		</form>
	);
}
