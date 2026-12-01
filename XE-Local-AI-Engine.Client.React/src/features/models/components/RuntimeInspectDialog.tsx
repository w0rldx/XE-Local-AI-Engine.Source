import { Alert, Badge, Button, Checkbox, Group, Loader, Radio, Stack, Text } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type {
	XeLocalAiEngineClientEndpointsRuntimesV1AddRuntimeModelRequest as AddRuntimeModelRequest,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeInspectionResponse as RuntimeInspection,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeVariantResponse as RuntimeVariant,
} from "@/core/api/generated";
import { formatBytes } from "@/core/formatting/BytesFormatting";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";
import { DialogShell } from "@/core/ui/components/DialogShell/DialogShell";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { RuntimeFitBadge } from "@/features/models/components/RuntimeFitBadge";

interface RuntimeInspectDialogProps {
	readonly opened: boolean;
	readonly onClose: () => void;
	readonly runtimeName: string;
	readonly repo: string;
	readonly inspection: RuntimeInspection | undefined;
	readonly error: unknown;
	// The variant to preselect (a catalog row's tested quant) unless it is missing or will not fit.
	readonly preferredLabel: string | undefined;
	readonly isAdding: boolean;
	readonly onConfirm: (request: AddRuntimeModelRequest) => void;
}

// i18n suffix under `pages.models.runtimes.inspect.quality.*` per GGUF quality tier the node reports.
const qualityTierKey: Readonly<Partial<Record<string, string>>> = {
	NearLossless: "nearLossless",
	SweetSpot: "sweetSpot",
	Balanced: "balanced",
	Small: "small",
	Minimal: "minimal",
};

// The tested variant when it fits, else the runtime's recommendation, else the first listed that is not a drafter: a
// speculative-decoding drafter is a companion, not a chat model, so only an explicit click selects one.
function defaultVariantId(variants: readonly RuntimeVariant[], preferredLabel: string | undefined): string | null {
	const preferred = variants.find(
		(variant) => variant.label.toLowerCase() === preferredLabel?.toLowerCase() && variant.fit?.verdict !== "WontFit",
	);
	return (
		(preferred ?? variants.find((variant) => variant.recommended) ?? variants.find((variant) => !variant.isDraft))?.id ?? null
	);
}

/**
 * The runtime's inspect step: what the node read from the repo (license, gate, publisher, refusals and warnings) and the
 * variant to download. The confirmed add starts the download; the node checks the repo again before any weight moves.
 */
export function RuntimeInspectDialog({
	opened,
	onClose,
	runtimeName,
	repo,
	inspection,
	error,
	preferredLabel,
	isAdding,
	onConfirm,
}: RuntimeInspectDialogProps) {
	const { t } = useTranslation();
	return (
		<DialogShell
			opened={opened}
			onClose={onClose}
			// Once inspected, the repository the node read: a renamed repo answers under its new owner, the one the add confirms.
			title={t("pages.models.runtimes.inspect.title", { repo: inspection?.repo ?? repo, runtime: runtimeName })}
			size="lg"
		>
			{error ? <InlineErrorAlert message={apiErrorMessage(error, t("pages.models.runtimes.inspect.error"))} /> : null}
			{!error && inspection === undefined ? (
				<Group gap="sm">
					<Loader size="sm" />
					<Text c="dimmed">{t("pages.models.runtimes.inspect.loading")}</Text>
				</Group>
			) : null}
			{inspection ? (
				<InspectionReport
					key={`${inspection.runtimeId}/${inspection.repo}`}
					inspection={inspection}
					preferredLabel={preferredLabel}
					isAdding={isAdding}
					onConfirm={onConfirm}
				/>
			) : null}
		</DialogShell>
	);
}

interface InspectionReportProps {
	readonly inspection: RuntimeInspection;
	readonly preferredLabel: string | undefined;
	readonly isAdding: boolean;
	readonly onConfirm: (request: AddRuntimeModelRequest) => void;
}

function InspectionReport({ inspection, preferredLabel, isAdding, onConfirm }: InspectionReportProps) {
	const { t } = useTranslation();
	const [variantId, setVariantId] = useState<string | null>(() => defaultVariantId(inspection.variants, preferredLabel));
	const [includeProjector, setIncludeProjector] = useState(true);
	const [publisherConfirmed, setPublisherConfirmed] = useState(false);
	const variant = inspection.variants.find((candidate) => candidate.id === variantId);
	// The download pairs the projector with every file but a drafter; the server refuses any other confirmed total.
	const takesProjector = inspection.hasProjector && includeProjector && variant?.isDraft !== true;
	const downloadBytes =
		variant === undefined ? undefined : variant.sizeBytes + (takesProjector ? (inspection.projectorSizeBytes ?? 0) : 0);
	const qualityLabel = (candidate: RuntimeVariant): string | undefined => {
		if (candidate.isDraft) {
			return t("pages.models.runtimes.inspect.draftHint");
		}
		const key = candidate.qualityTier == null ? undefined : qualityTierKey[candidate.qualityTier];
		return key === undefined ? undefined : t(`pages.models.runtimes.inspect.quality.${key}`);
	};
	// A repo can hold several files with one quant label (bf16_q8_0, f16_q8_0, q8_0); the file name tells them apart.
	const labelCounts = new Map<string, number>();
	for (const candidate of inspection.variants) {
		labelCounts.set(candidate.label, (labelCounts.get(candidate.label) ?? 0) + 1);
	}
	const variantLabel = (candidate: RuntimeVariant): string =>
		(labelCounts.get(candidate.label) ?? 0) > 1 ? `${candidate.label} (${candidate.id})` : candidate.label;
	const curated = inspection.catalogModelId != null;
	const blocked = inspection.refusals.length > 0 || inspection.alreadyAddedRoutingId != null;
	const needsPublisherConfirmation = !curated && !inspection.isTrustedPublisher;
	const canAdd =
		!blocked && (curated || variant !== undefined) && (!needsPublisherConfirmation || publisherConfirmed) && !isAdding;

	const confirm = (): void => {
		if (curated) {
			// A curated repo is added from its catalog entry, which pins everything itself.
			onConfirm({ runtimeId: inspection.runtimeId, catalogModelId: inspection.catalogModelId });
			return;
		}
		onConfirm({
			runtimeId: inspection.runtimeId,
			repo: inspection.repo,
			revision: inspection.revision,
			variantId: variant?.id,
			manifestDigest: inspection.manifestDigest,
			confirmedDownloadBytes: downloadBytes,
			includeProjector: inspection.hasProjector ? includeProjector : undefined,
			confirmUnverifiedPublisher: needsPublisherConfirmation ? publisherConfirmed : undefined,
		});
	};

	return (
		<Stack gap="md" data-testid="runtime-inspection">
			<Group gap="xs">
				<Text size="sm">{t("pages.models.runtimes.inspect.license", { license: inspection.license ?? "—" })}</Text>
				{inspection.isGated ? (
					<Badge color="yellow" variant="light">
						{t("pages.models.runtimes.gated")}
					</Badge>
				) : null}
				{inspection.isTrustedPublisher ? null : (
					<Badge color="orange" variant="light">
						{t("pages.models.runtimes.untrustedPublisher")}
					</Badge>
				)}
				{inspection.detectedCapabilities.map((capability) => (
					<Badge key={capability} variant="outline" color="gray">
						{t(`pages.models.options.choices.${capability}`, { defaultValue: capability })}
					</Badge>
				))}
			</Group>
			{inspection.alreadyAddedRoutingId ? (
				<Alert color="blue">
					{t("pages.models.runtimes.inspect.alreadyAdded", { model: withoutRuntimeScheme(inspection.alreadyAddedRoutingId) })}
				</Alert>
			) : null}
			{inspection.refusals.length > 0 ? (
				<Alert color="red" title={t("pages.models.runtimes.inspect.refused")}>
					<Stack gap={4}>
						{inspection.refusals.map((issue) => (
							<Text key={`${issue.code}:${issue.message}`} size="sm">
								{issue.message}
							</Text>
						))}
					</Stack>
				</Alert>
			) : null}
			{needsPublisherConfirmation && !blocked && !inspection.warnings.some((issue) => issue.code === "UntrustedPublisher") ? (
				<Alert color="yellow" data-testid="runtime-inspection-publisher-warning">
					{t("pages.models.runtimes.inspect.untrustedPublisherWarning")}
				</Alert>
			) : null}
			{inspection.warnings.map((issue) => (
				<Alert key={`${issue.code}:${issue.message}`} color="yellow">
					{issue.message}
				</Alert>
			))}
			{curated ? (
				<Text size="sm">{t("pages.models.runtimes.inspect.curated")}</Text>
			) : (
				<Radio.Group value={variantId} onChange={setVariantId} label={t("pages.models.runtimes.inspect.variant")}>
					<Stack gap={6} mt={4}>
						{inspection.variants.map((candidate) => (
							<Radio
								key={candidate.id}
								value={candidate.id}
								disabled={blocked}
								description={qualityLabel(candidate)}
								label={
									<Group gap="xs">
										<Text size="sm">{`${variantLabel(candidate)} · ${formatBytes(candidate.sizeBytes)}`}</Text>
										{candidate.isDynamic ? (
											<Badge size="sm" color="grape" variant="light">
												{t("pages.models.runtimes.inspect.dynamic")}
											</Badge>
										) : null}
										{candidate.isDraft ? (
											<Badge size="sm" color="gray" variant="light">
												{t("pages.models.runtimes.inspect.draft")}
											</Badge>
										) : null}
										{candidate.recommended ? (
											<Badge size="sm" variant="light">
												{t("pages.models.runtimes.inspect.recommended")}
											</Badge>
										) : null}
										<RuntimeFitBadge verdict={candidate.fit?.verdict} />
									</Group>
								}
							/>
						))}
					</Stack>
				</Radio.Group>
			)}
			{inspection.hasProjector && !curated ? (
				<Checkbox
					checked={includeProjector}
					onChange={(event) => setIncludeProjector(event.currentTarget.checked)}
					label={
						inspection.projectorSizeBytes == null
							? t("pages.models.runtimes.inspect.projector")
							: t("pages.models.runtimes.inspect.projectorWithSize", { size: formatBytes(inspection.projectorSizeBytes) })
					}
					description={t("pages.models.gguf.download.projector.description")}
				/>
			) : null}
			{needsPublisherConfirmation && !blocked ? (
				<Checkbox
					checked={publisherConfirmed}
					onChange={(event) => setPublisherConfirmed(event.currentTarget.checked)}
					label={t("pages.models.runtimes.inspect.confirmPublisher")}
					description={inspection.repo}
				/>
			) : null}
			<Group justify="flex-end">
				<Button onClick={confirm} disabled={!canAdd} loading={isAdding}>
					{downloadBytes !== undefined && !curated
						? t("pages.models.runtimes.inspect.addWithSize", { size: formatBytes(downloadBytes) })
						: t("pages.models.runtimes.inspect.add")}
				</Button>
			</Group>
		</Stack>
	);
}
