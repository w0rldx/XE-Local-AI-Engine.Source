import {
	Alert,
	Anchor,
	Badge,
	Button,
	Checkbox,
	Group,
	List,
	NumberInput,
	Select,
	SimpleGrid,
	Stack,
	Switch,
	Text,
} from "@mantine/core";
import { IconAlertTriangle, IconShieldCheck } from "@tabler/icons-react";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type {
	XeLocalAiEngineClientEndpointsVllmV1VllmCustomModelChangeResponse as VllmCustomModelChange,
	XeLocalAiEngineClientEndpointsVllmV1VllmCustomModelReportResponse as VllmCustomModelReportResponse,
	XeLocalAiEngineClientEndpointsVllmV1VllmModelResponse as VllmModel,
} from "@/core/api/generated";
import { formatBytes, formatOneDecimal } from "@/core/formatting/BytesFormatting";
import { formatNumber } from "@/core/formatting/NumberFormatting";
import { FieldWithInfo } from "@/core/ui/components/FieldInfo/FieldInfo";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { toast } from "@/core/ui/notifications/Toast";
import { useAddVllmCustomModel, useUpdateVllmCustomModel } from "@/features/node-settings/queries/useVllm";

const translationPrefix = "pages.nodeSettings.vllm.custom";

// The server's closed parser sets (VllmCatalog.ToolParserName / ReasoningParserName); it refuses any other name.
const toolParsers = ["hermes", "llama3_json", "qwen3_coder", "gemma4"] as const;
const reasoningParsers = ["qwen3", "gemma4"] as const;
// Thinking is one switch on the wire's three linked capabilities: the server accepts Reasoning only with the switch.
const thinkingCapabilities = ["Reasoning", "ThinkingSwitch", "ThinkingBudgetCandidate"] as const;
// The server's hard limits (D6): context 512 up to the native maximum, 1 to 64 sequences, at most 0.95 of the card.
const minContext = 512;
const maxSequences = 64;
const gpuShare = 0.95;

// The fields clamp on blur, not per keystroke (a strict minimum rejects the first digit of every value), so submit re-checks the range.
// Mantine keeps a value it cannot store as a number ("8.", "8.0", "-") as a string, even after blur: submit reads it as Number()
// does, and NaN fails both comparisons.
const inRange = (value: number, min: number, max: number): boolean => value >= min && value <= max;

/** The effective launch settings an added model carries; the inspect details and a model row share these fields. */
type CustomSettings = Pick<
	VllmModel,
	"maxModelLen" | "maxNumSeqs" | "gpuMemoryGiB" | "toolParser" | "reasoningParser" | "capabilities" | "nativeMaxContext"
>;

type VllmCustomModelReportProps =
	| {
			/** Add mode: the pre-check of one repo. */
			readonly report: VllmCustomModelReportResponse;
			readonly onDone: () => void;
	  }
	| {
			/** Edit mode: an added model's current settings, saved with PATCH. */
			readonly model: VllmModel;
			readonly gpuTotalMiB: number;
			readonly onDone: () => void;
	  };

/**
 * The pre-check of a Hugging Face repo and the launch-settings form an added model is created or edited with. A refusal
 * leaves nothing to add; a passing report shows its warnings, facts and estimate, and Add needs the exact download size
 * confirmed, plus the untrusted-content confirmation for a publisher that is not a known packager.
 */
export function VllmCustomModelReport(props: VllmCustomModelReportProps) {
	const { t } = useTranslation();
	if ("model" in props) {
		return (
			<CustomModelSettingsForm settings={props.model} gpuTotalMiB={props.gpuTotalMiB} model={props.model} onDone={props.onDone} />
		);
	}

	const { report } = props;
	if (!report.isAccepted || report.refusals.length > 0 || !report.model) {
		return (
			<Alert color="red" title={t(`${translationPrefix}.refused`)} data-testid="vllm-custom-refused">
				<List size="sm">
					{report.refusals.map((refusal) => (
						<List.Item key={refusal.code}>{refusal.message}</List.Item>
					))}
				</List>
			</Alert>
		);
	}

	return (
		<CustomModelSettingsForm settings={report.model} gpuTotalMiB={report.gpuTotalMiB} report={report} onDone={props.onDone} />
	);
}

interface CustomModelSettingsFormProps {
	readonly settings: CustomSettings;
	readonly gpuTotalMiB: number;
	readonly report?: VllmCustomModelReportResponse;
	readonly model?: VllmModel;
	readonly onDone: () => void;
}

function CustomModelSettingsForm({ settings, gpuTotalMiB, report, model, onDone }: CustomModelSettingsFormProps) {
	const { t } = useTranslation();
	const add = useAddVllmCustomModel();
	const update = useUpdateVllmCustomModel();
	const [maxModelLen, setMaxModelLen] = useState<number | string>(settings.maxModelLen);
	const [maxNumSeqs, setMaxNumSeqs] = useState<number | string>(settings.maxNumSeqs);
	// Empty launches with the server's estimate at the chosen context and sequences. An edit starts from a share the operator set,
	// so an unchanged save keeps it and clearing it asks for a fresh estimate; an estimated share stays empty and follows the edit.
	const [gpuMemoryGiB, setGpuMemoryGiB] = useState<number | string>(model?.gpuMemoryExplicit ? model.gpuMemoryGiB : "");
	const [toolParser, setToolParser] = useState<string | null>(settings.toolParser ?? null);
	const [reasoningParser, setReasoningParser] = useState<string | null>(settings.reasoningParser ?? null);
	const [tools, setTools] = useState(settings.capabilities.includes("Tools"));
	const [thinking, setThinking] = useState(settings.capabilities.includes("ThinkingSwitch"));
	const [bytesConfirmed, setBytesConfirmed] = useState(false);
	const [publisherConfirmed, setPublisherConfirmed] = useState(false);

	const nativeMax = settings.nativeMaxContext ?? settings.maxModelLen;
	const maxGiB = Math.floor(((gpuShare * gpuTotalMiB) / 1024) * 10) / 10;
	const toolsOn = tools && toolParser !== null;
	const thinkingOn = thinking && reasoningParser !== null;
	const untrusted = report !== undefined && !report.isTrustedPublisher;
	// Every report carries the untrusted-content residual; a known publisher shows its badge instead, and the residual stays in the
	// untrusted publisher's confirmation.
	const warnings = (report?.warnings ?? []).filter((warning) => untrusted || warning.code !== "UntrustedContent");
	const mutation = report ? add : update;
	const context = Number(maxModelLen);
	const sequences = Number(maxNumSeqs);
	// Only an empty field asks for the server's estimate.
	const share = gpuMemoryGiB === "" ? null : Number(gpuMemoryGiB);
	const numbersValid =
		inRange(context, minContext, nativeMax) &&
		inRange(sequences, 1, maxSequences) &&
		(share === null || inRange(share, 1, maxGiB));
	const canSubmit = numbersValid && (report === undefined || (bytesConfirmed && (publisherConfirmed || !untrusted)));

	const onSuccess = (data: VllmCustomModelChange): void => {
		if (data.warning) {
			toast.warning(data.warning);
		} else {
			toast.success(t(`${translationPrefix}.${report ? "added" : "saved"}`));
		}
		onDone();
	};

	const submit = (): void => {
		if (!numbersValid) {
			return;
		}
		const overrides = {
			maxModelLen: context,
			maxNumSeqs: sequences,
			gpuMemoryGiB: share,
			toolParser,
			reasoningParser,
			capabilities: [...(toolsOn ? ["Tools"] : []), ...(thinkingOn ? thinkingCapabilities : [])],
		};
		if (report?.revision && report.manifestDigest) {
			add.mutate(
				{
					body: {
						repoId: report.repoId,
						revision: report.revision,
						manifestDigest: report.manifestDigest,
						confirmedDownloadBytes: report.downloadBytes,
						confirmUnverifiedPublisher: publisherConfirmed,
						overrides,
					},
				},
				{ onSuccess },
			);
		} else if (model) {
			update.mutate({ path: { id: model.id }, body: { overrides } }, { onSuccess });
		}
	};

	const label = (key: string): string => t(`${translationPrefix}.settings.${key}`);
	const help = (key: string): string => t(`${translationPrefix}.settings.${key}Info`);
	const none = t(`${translationPrefix}.settings.none`);

	return (
		<Stack gap="sm" data-testid="vllm-custom-report">
			{report?.model ? (
				<>
					<Group gap="xs">
						<Anchor href={`https://huggingface.co/${report.repoId}`} target="_blank" rel="noopener noreferrer" fw={500}>
							{report.repoId}
						</Anchor>
						{report.isGated ? (
							<Badge color="yellow" variant="light" size="sm">
								{t(`${translationPrefix}.gated`)}
							</Badge>
						) : null}
						{untrusted ? (
							<Badge color="orange" variant="light" size="sm" leftSection={<IconAlertTriangle size={12} />}>
								{t(`${translationPrefix}.untrustedPublisher`)}
							</Badge>
						) : (
							<Badge color="teal" variant="light" size="sm" leftSection={<IconShieldCheck size={12} />}>
								{t(`${translationPrefix}.trustedPublisher`)}
							</Badge>
						)}
					</Group>
					<Text size="sm" c="dimmed" data-testid="vllm-custom-facts">
						{t(`${translationPrefix}.facts`, {
							architecture: report.model.architecture,
							quantization: report.model.quantization,
							capability: report.model.minComputeCapability,
							context: formatNumber(report.model.nativeMaxContext),
							license: report.license ?? t(`${translationPrefix}.noLicense`),
						})}
					</Text>
					<Text size="sm" data-testid="vllm-custom-estimate">
						{t(`${translationPrefix}.estimate`, {
							gib: formatOneDecimal(report.model.gpuMemoryGiB),
							context: formatNumber(report.model.maxModelLen),
							seqs: report.model.maxNumSeqs,
						})}{" "}
						<Text span={true} c="dimmed">
							{t(`${translationPrefix}.estimateCaveat`)}
						</Text>
					</Text>
					{warnings.length > 0 ? (
						<Alert color="yellow" title={t(`${translationPrefix}.warnings`)} data-testid="vllm-custom-warnings">
							<List size="sm">
								{warnings.map((warning) => (
									<List.Item key={warning.code}>{warning.message}</List.Item>
								))}
							</List>
						</Alert>
					) : null}
				</>
			) : null}

			<SimpleGrid cols={{ base: 1, sm: 3 }}>
				<FieldWithInfo label={label("maxModelLen")} text={help("maxModelLen")}>
					<NumberInput
						label={label("maxModelLen")}
						min={minContext}
						max={nativeMax}
						allowDecimal={false}
						clampBehavior="blur"
						value={maxModelLen}
						onChange={setMaxModelLen}
					/>
				</FieldWithInfo>
				<FieldWithInfo label={label("maxNumSeqs")} text={help("maxNumSeqs")}>
					<NumberInput
						label={label("maxNumSeqs")}
						min={1}
						max={maxSequences}
						allowDecimal={false}
						clampBehavior="blur"
						value={maxNumSeqs}
						onChange={setMaxNumSeqs}
					/>
				</FieldWithInfo>
				<FieldWithInfo label={label("gpuMemoryGiB")} text={help("gpuMemoryGiB")}>
					<NumberInput
						label={label("gpuMemoryGiB")}
						placeholder={t(`${translationPrefix}.settings.gpuMemoryGiBPlaceholder`, {
							gib: formatOneDecimal(settings.gpuMemoryGiB),
						})}
						min={1}
						max={maxGiB}
						decimalScale={1}
						clampBehavior="blur"
						value={gpuMemoryGiB}
						onChange={setGpuMemoryGiB}
					/>
				</FieldWithInfo>
			</SimpleGrid>
			<SimpleGrid cols={{ base: 1, sm: 2 }}>
				<Stack gap={6}>
					<FieldWithInfo label={label("toolParser")} text={help("toolParser")}>
						<Select
							label={label("toolParser")}
							data={[{ value: "", label: none }, ...toolParsers.map((value) => ({ value, label: value }))]}
							value={toolParser ?? ""}
							allowDeselect={false}
							onChange={(value) => setToolParser(value ? value : null)}
						/>
					</FieldWithInfo>
					<FieldWithInfo label={label("tools")} text={help("tools")}>
						<Switch
							label={label("tools")}
							checked={toolsOn}
							disabled={toolParser === null}
							onChange={(event) => setTools(event.currentTarget.checked)}
						/>
					</FieldWithInfo>
				</Stack>
				<Stack gap={6}>
					<FieldWithInfo label={label("reasoningParser")} text={help("reasoningParser")}>
						<Select
							label={label("reasoningParser")}
							data={[{ value: "", label: none }, ...reasoningParsers.map((value) => ({ value, label: value }))]}
							value={reasoningParser ?? ""}
							allowDeselect={false}
							onChange={(value) => setReasoningParser(value ? value : null)}
						/>
					</FieldWithInfo>
					<FieldWithInfo label={label("thinking")} text={help("thinking")}>
						<Switch
							label={label("thinking")}
							checked={thinkingOn}
							disabled={reasoningParser === null}
							onChange={(event) => setThinking(event.currentTarget.checked)}
						/>
					</FieldWithInfo>
				</Stack>
			</SimpleGrid>

			{report ? (
				<Stack gap="xs">
					<Checkbox
						checked={bytesConfirmed}
						onChange={(event) => setBytesConfirmed(event.currentTarget.checked)}
						label={t(`${translationPrefix}.confirmBytes`, {
							size: formatBytes(report.downloadBytes),
							bytes: formatNumber(report.downloadBytes),
						})}
					/>
					{untrusted ? (
						<Checkbox
							checked={publisherConfirmed}
							onChange={(event) => setPublisherConfirmed(event.currentTarget.checked)}
							label={t(`${translationPrefix}.confirmUntrusted`)}
						/>
					) : null}
				</Stack>
			) : null}

			{mutation.error ? (
				<InlineErrorAlert
					message={apiErrorMessage(mutation.error, t(`${translationPrefix}.${report ? "addError" : "saveError"}`))}
				/>
			) : null}
			<Group justify="flex-end">
				<Button disabled={!canSubmit} loading={mutation.isPending} onClick={submit}>
					{t(`${translationPrefix}.${report ? "addButton" : "save"}`)}
				</Button>
			</Group>
		</Stack>
	);
}
