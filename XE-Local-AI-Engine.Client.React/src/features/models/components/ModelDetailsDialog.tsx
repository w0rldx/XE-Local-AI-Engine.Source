import { Alert, Badge, Button, Code, Group, Loader, Select, Stack, Tabs, Text } from "@mantine/core";
import { IconArrowBackUp } from "@tabler/icons-react";
import { lazy, Suspense, useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type { XeLocalAiEngineClientEndpointsLocalModelsV1LocalModelDetailsResponse } from "@/core/api/generated";
import { formatCount } from "@/core/formatting/NumberFormatting";
import { LLAMACPP_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { sameRepoVariants } from "@/core/models/ModelVariants";
import { DialogShell } from "@/core/ui/components/DialogShell/DialogShell";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { ModelFitPanel } from "@/features/model-fit/components/ModelFitPanel";
import { LaunchOptionsPanel } from "@/features/models/components/LaunchOptionsPanel";
import type { LocalModelViewModel } from "@/features/models/models/LocalModelModel";
import { buildKindOptions, capabilityLabel, kindBadgeColor, kindLabel } from "@/features/models/models/ModelKindFormatters";

// Shared with Model Lab and measured under its lazy budget, so opening a model's details does not fetch it.
const ModelInspectPanel = lazy(() =>
	import("@/core/models/inspect/ModelInspectPanel").then((module) => ({ default: module.ModelInspectPanel })),
);

type LocalModelDetails = XeLocalAiEngineClientEndpointsLocalModelsV1LocalModelDetailsResponse;

interface ModelDetailsDialogProps {
	opened: boolean;
	onClose: () => void;
	model: LocalModelViewModel | undefined;
	installedModels: LocalModelViewModel[];
	details: LocalModelDetails | undefined;
	detailsLoading: boolean;
	// The details read's failure, shown as the server's own message rather than as Unknown fields.
	detailsError: unknown;
	// The model has a runtime row, so its runtime's typed launch options apply.
	showLaunchOptions: boolean;
	// The model list offers the model. One still downloading or awaiting its verification has no details, kind or fit
	// yet, so only its launch options show.
	offered: boolean;
	isActionPending: boolean;
	modelFitEnabled: boolean;
	onSetKind: (modelName: string, kind: string) => void;
	onResetKind: (modelName: string) => void;
}

interface ModelDetailsBodyProps {
	model: LocalModelViewModel;
	installedModels: LocalModelViewModel[];
	details: LocalModelDetails | undefined;
	detailsLoading: boolean;
	// The details read's failure, shown as the server's own message rather than as Unknown fields.
	detailsError: unknown;
	// The model has a runtime row, so its runtime's typed launch options apply.
	showLaunchOptions: boolean;
	offered: boolean;
	isActionPending: boolean;
	modelFitEnabled: boolean;
	onSetKind: (modelName: string, kind: string) => void;
	onResetKind: (modelName: string) => void;
}

// The tabbed body of the model details dialog. Split out so it mounts fresh each time the dialog opens (Mantine
// Modal unmounts children when closed) — that resets the active tab and means the Fit tab's cache-only llmfit query
// only fires once the operator opens the dialog and switches to that tab.
function ModelDetailsBody({
	model,
	installedModels,
	details,
	detailsLoading,
	detailsError,
	showLaunchOptions,
	offered,
	isActionPending,
	modelFitEnabled,
	onSetKind,
	onResetKind,
}: ModelDetailsBodyProps) {
	const { t } = useTranslation();
	const [tab, setTab] = useState<string | null>(offered ? "overview" : "options");
	const hasLicenseOrTemplate = Boolean(details?.template || details?.license);
	// The GGUF inspector reads the registered file, which only an offered llama.cpp-served model has.
	const showInspect = offered && model.runtimeId === LLAMACPP_RUNTIME_ID;
	// The kind override is stored for a llama.cpp model (or a bare name) only; the node refuses another runtime's id.
	const canOverrideKind = model.runtimeId === null || model.runtimeId === LLAMACPP_RUNTIME_ID;

	// Fit content is computed here (not as a chained JSX ternary) to keep the panel readable: when model-fit is off
	// show a disabled note; otherwise mount the cache-only llmfit query only while the Fit tab is the active one.
	let fitContent = (
		<Text c="dimmed">{t("pages.models.details.fitDisabled", "Model-fit recommendations are disabled on this node.")}</Text>
	);
	if (modelFitEnabled) {
		// Recommendations name a model by its artifact key.
		fitContent = tab === "fit" ? <ModelFitPanel modelName={model.artifactKey} /> : <span />;
	}

	return (
		<Tabs value={tab} onChange={setTab} keepMounted={false}>
			<Tabs.List>
				{offered ? (
					<>
						<Tabs.Tab value="overview">{t("pages.models.details.tabs.overview", "Overview")}</Tabs.Tab>
						<Tabs.Tab value="type">{t("pages.models.type.columnHeader", "Type")}</Tabs.Tab>
						<Tabs.Tab value="license">{t("pages.models.details.tabs.license", "License & template")}</Tabs.Tab>
						<Tabs.Tab value="fit">{t("pages.models.details.tabs.fit", "Fit")}</Tabs.Tab>
					</>
				) : null}
				{showLaunchOptions ? <Tabs.Tab value="options">{t("pages.models.details.tabs.options")}</Tabs.Tab> : null}
				{showInspect ? (
					<Tabs.Tab value="inspect" data-testid="model-inspect-tab">
						{t("pages.models.inspect.tab", "Inspect")}
					</Tabs.Tab>
				) : null}
			</Tabs.List>

			<Tabs.Panel value="overview" pt="md">
				<Stack gap="sm">
					{detailsLoading ? <Loader size="sm" /> : null}
					{detailsError ? (
						<InlineErrorAlert message={apiErrorMessage(detailsError, t("pages.models.details.loadError"))} />
					) : null}
					<Text>{t("pages.models.details.parameterSize", "Parameter size: {{value}}", { value: model.parameterSizeLabel })}</Text>
					<Text>{t("pages.models.details.family", "Family: {{value}}", { value: model.familyLabel })}</Text>
					<Text>{t("pages.models.details.quantization", "Quantization: {{value}}", { value: model.quantizationLabel })}</Text>
					<Text>
						{t("pages.models.details.origin", "{{label}}: {{value}}", {
							label: t("pages.models.local.origin.label", "Origin"),
							value:
								model.origin === "imported"
									? t("pages.models.local.origin.imported", "Imported")
									: model.origin === "huggingface"
										? t("pages.models.local.origin.huggingFace", "Hugging Face")
										: t("pages.models.local.origin.legacy", "Legacy / unknown"),
						})}
					</Text>
					<Text>
						{t("pages.models.details.contextLength", "Context length: {{value}}", {
							value:
								details?.maxContextTokens == null
									? t("pages.models.details.unknown", "Unknown")
									: formatCount(details.maxContextTokens),
						})}
					</Text>
					{details?.system ? (
						<Alert color="blue">
							{t("pages.models.details.systemPrompt", "System prompt: {{value}}", { value: details.system })}
						</Alert>
					) : null}
				</Stack>
			</Tabs.Panel>

			<Tabs.Panel value="type" pt="md">
				<Stack gap="md">
					<Group gap="sm" align="center">
						<Badge color={kindBadgeColor(model.kind)} variant="light" data-testid={`model-kind-badge-${model.modelName}`}>
							{kindLabel(t, model.kind)}
						</Badge>
						{model.isOverridden ? (
							<Group gap={6} align="center">
								<Text size="sm" c="dimmed">
									{t("pages.models.details.detected", "Detected: {{kind}}", { kind: kindLabel(t, model.detectedKind) })}
								</Text>
								<Button
									variant="subtle"
									size="xs"
									color="gray"
									leftSection={<IconArrowBackUp size={14} />}
									disabled={isActionPending}
									aria-label={t("pages.models.type.resetAria", "Reset {{name}} type to detected", { name: model.displayName })}
									onClick={() => onResetKind(model.modelName)}
								>
									{t("pages.models.type.reset", "Reset to detected")}
								</Button>
							</Group>
						) : null}
					</Group>

					{model.capabilities.length > 0 ? (
						<Group gap={4}>
							{model.capabilities.map((capability) => (
								<Badge key={capability} size="xs" variant="outline" color="gray">
									{capabilityLabel(t, capability)}
								</Badge>
							))}
						</Group>
					) : null}

					{canOverrideKind ? (
						<Select
							label={t("pages.models.type.overrideLabel", "Override type")}
							aria-label={t("pages.models.type.overrideAria", "Override type for {{name}}", { name: model.displayName })}
							data={buildKindOptions(t, model.kind)}
							value={model.kind}
							allowDeselect={false}
							disabled={isActionPending}
							w={220}
							onChange={(value) => {
								if (value && value !== model.kind) {
									onSetKind(model.modelName, value);
								}
							}}
						/>
					) : null}
				</Stack>
			</Tabs.Panel>

			<Tabs.Panel value="license" pt="md">
				<Stack gap="lg">
					{details?.template ? (
						<Stack gap={4}>
							<Text fw={600} size="sm">
								{t("pages.models.details.template", "Template")}
							</Text>
							<Code block={true} style={{ whiteSpace: "pre-wrap" }} data-testid="model-template-content">
								{details.template}
							</Code>
						</Stack>
					) : null}
					{details?.license ? (
						<Stack gap={4}>
							<Text fw={600} size="sm">
								{t("pages.models.details.license", "License")}
							</Text>
							<Code block={true} style={{ whiteSpace: "pre-wrap" }} data-testid="model-license-content">
								{details.license}
							</Code>
						</Stack>
					) : null}
					{!hasLicenseOrTemplate ? (
						<Text c="dimmed">{t("pages.models.details.empty", "No license or template provided for this model.")}</Text>
					) : null}
				</Stack>
			</Tabs.Panel>

			<Tabs.Panel value="fit" pt="md">
				{fitContent}
			</Tabs.Panel>

			{showLaunchOptions ? (
				<Tabs.Panel value="options" pt="md">
					{tab === "options" ? <LaunchOptionsPanel modelId={model.modelName} /> : <span />}
				</Tabs.Panel>
			) : null}

			{showInspect ? (
				<Tabs.Panel value="inspect" pt="md">
					{tab === "inspect" ? (
						<Suspense fallback={<Loader size="sm" />}>
							<ModelInspectPanel
								modelName={model.modelName}
								compareCandidates={sameRepoVariants(model.modelName, installedModels)}
							/>
						</Suspense>
					) : (
						<span />
					)}
				</Tabs.Panel>
			) : null}
		</Tabs>
	);
}

// Per-model details dialog: details, license/template, the editable type override and llmfit fit info in one tabbed
// dialog opened by clicking a model name.
export function ModelDetailsDialog({
	opened,
	onClose,
	model,
	installedModels,
	details,
	detailsLoading,
	detailsError,
	showLaunchOptions,
	offered,
	isActionPending,
	modelFitEnabled,
	onSetKind,
	onResetKind,
}: ModelDetailsDialogProps) {
	const { t } = useTranslation();

	return (
		<DialogShell
			opened={opened}
			onClose={onClose}
			title={model?.displayName ?? t("pages.models.details.title", "Model details")}
			size="lg"
		>
			{model ? (
				<ModelDetailsBody
					key={model.modelName}
					model={model}
					installedModels={installedModels}
					details={details}
					detailsLoading={detailsLoading}
					detailsError={detailsError}
					showLaunchOptions={showLaunchOptions}
					offered={offered}
					isActionPending={isActionPending}
					modelFitEnabled={modelFitEnabled}
					onSetKind={onSetKind}
					onResetKind={onResetKind}
				/>
			) : null}
		</DialogShell>
	);
}
