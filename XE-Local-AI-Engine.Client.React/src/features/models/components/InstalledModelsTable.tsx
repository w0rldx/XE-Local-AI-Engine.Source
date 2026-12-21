import { ActionIcon, Badge, Group, Loader, Progress, Stack, Text, Tooltip } from "@mantine/core";
import { IconArrowBackUp, IconCheck, IconEye, IconPlayerPlay, IconShieldCheck, IconTrash } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";

import { formatBytes } from "@/core/formatting/BytesFormatting";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { STRATA_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { EmptyState } from "@/core/ui/components/EmptyState/EmptyState";
import { ResponsiveTable, type ResponsiveTableColumn } from "@/core/ui/components/ResponsiveTable/ResponsiveTable";
import type { InstalledModelRow } from "@/features/models/models/LocalModelModel";
import { capabilityBadgeColor, capabilityLabel, kindBadgeColor, kindLabel } from "@/features/models/models/ModelKindFormatters";

interface InstalledModelsTableProps {
	models: readonly InstalledModelRow[];
	isActionPending: boolean;
	// The runtimes listing has not answered yet: a row's state is unknown, not absent.
	runtimeStatesLoading: boolean;
	onOpenDetails: (modelName: string) => void;
	onSetDefault: (modelName: string) => void;
	onDelete: (modelName: string) => void;
	onResetKind: (modelName: string) => void;
	onVerify: (modelName: string) => void;
	onResumeDownload: (modelName: string) => void;
}

// A model whose record is settled enough to delete; a running transfer or delete finishes first.
const deletableStates = new Set(["Downloaded", "Interrupted", "Missing", "Invalid"]);

// Full-width presentation of the installed local models. The Type column is read-only here (effective-kind badge,
// raw capability badges, and a quick reset-to-detected affordance for overridden models) — the editable override
// Select lives in the per-model details dialog so it does not crowd the row. Clicking a model name opens that
// dialog; per-row Set-default and Delete actions stay in the Actions column.
export function InstalledModelsTable({
	models,
	isActionPending,
	runtimeStatesLoading,
	onOpenDetails,
	onSetDefault,
	onDelete,
	onResetKind,
	onVerify,
	onResumeDownload,
}: InstalledModelsTableProps) {
	const { t } = useTranslation();

	const columns: readonly ResponsiveTableColumn<InstalledModelRow>[] = [
		{
			key: "name",
			header: t("pages.models.local.columns.name", "Name"),
			primary: true,
			cell: (model) => (
				<Group gap="xs" align="center">
					<Text fw={500} style={{ wordBreak: "break-word" }}>
						{model.displayName}
					</Text>
					{model.isSelected ? <Badge color="green">{t("pages.models.local.defaultBadge", "Default")}</Badge> : null}
					{model.origin === "imported" ? (
						<Badge color="violet" variant="light">
							{t("pages.models.local.origin.imported", "Imported")}
						</Badge>
					) : null}
					{model.runtime?.tested ? (
						<Badge color="teal" variant="light">
							{t("pages.models.runtimes.testedConfiguration")}
						</Badge>
					) : null}
				</Group>
			),
		},
		{
			key: "runtime",
			header: t("pages.models.local.columns.runtime"),
			cell: (model) => model.runtimeName ?? "—",
		},
		{
			key: "state",
			header: t("pages.models.local.columns.state"),
			cell: (model) =>
				model.runtime === null && model.runtimeId !== null && runtimeStatesLoading ? (
					<Loader size={12} aria-label={t("pages.models.local.stateLoading")} />
				) : (
					<RuntimeStateCell model={model} />
				),
		},
		{
			key: "type",
			header: t("pages.models.type.columnHeader", "Type"),
			// Only a model the list offers has a kind; one still downloading or awaiting verification has none yet.
			cell: (model) =>
				model.offered ? (
					<Stack gap={6}>
						<Group gap={6} align="center">
							<Badge color={kindBadgeColor(model.kind)} variant="light" data-testid={`model-kind-badge-${model.modelName}`}>
								{kindLabel(t, model.kind)}
							</Badge>
							{model.isOverridden ? (
								<Tooltip label={t("pages.models.type.reset", "Reset to detected")} withArrow={true}>
									<ActionIcon
										aria-label={t("pages.models.type.resetAria", "Reset {{name}} type to detected", {
											name: model.displayName,
										})}
										variant="subtle"
										color="gray"
										disabled={isActionPending}
										onClick={() => onResetKind(model.modelName)}
									>
										<IconArrowBackUp size={16} />
									</ActionIcon>
								</Tooltip>
							) : null}
						</Group>
						{model.capabilities.length > 0 ? (
							<Group gap={4}>
								{model.capabilities.map((capability) => (
									<Badge key={capability} size="xs" variant="outline" color={capabilityBadgeColor(capability)}>
										{capabilityLabel(t, capability)}
									</Badge>
								))}
							</Group>
						) : null}
					</Stack>
				) : (
					"—"
				),
		},
		{ key: "size", header: t("pages.models.local.columns.size", "Size"), cell: (model) => model.sizeLabel },
		{ key: "modified", header: t("pages.models.local.columns.modified", "Modified"), cell: (model) => model.modifiedDateLabel },
		{ key: "family", header: t("pages.models.local.columns.family", "Family"), cell: (model) => model.familyLabel },
		{
			key: "quantization",
			header: t("pages.models.local.columns.quantization", "Quantization"),
			cell: (model) => model.quantizationLabel,
		},
	];

	return (
		<ResponsiveTable
			rows={models}
			columns={columns}
			rowKey={(model) => model.modelName}
			minWidth={1040}
			empty={<EmptyState message={t("pages.models.local.empty", "No local models found.")} />}
			data-testid="installed-models-table"
			data-tour="set-default-model"
			actionsHeader={t("pages.models.local.columns.actions", "Actions")}
			actions={(model) => (
				<>
					<Tooltip label={t("pages.models.local.actions.viewDetails", "View details")} withArrow={true}>
						<ActionIcon
							aria-label={t("pages.models.local.actions.viewDetailsAria", "View {{name}} details", {
								name: model.displayName,
							})}
							variant="subtle"
							data-testid={`model-details-button-${model.modelName}`}
							onClick={() => onOpenDetails(model.modelName)}
						>
							<IconEye size={16} />
						</ActionIcon>
					</Tooltip>
					{model.offered ? (
						<Tooltip label={t("pages.models.local.actions.setDefault", "Set as default model")} withArrow={true}>
							<ActionIcon
								aria-label={t("pages.models.local.actions.setDefaultAria", "Set {{name}} as default", {
									name: model.displayName,
								})}
								variant="subtle"
								color="green"
								disabled={isActionPending}
								onClick={() => onSetDefault(model.modelName)}
							>
								<IconCheck size={16} />
							</ActionIcon>
						</Tooltip>
					) : null}
					{model.runtime?.state === "Downloaded" ? (
						<Tooltip label={t("pages.models.local.actions.verify")} withArrow={true}>
							<ActionIcon
								aria-label={t("pages.models.local.actions.verifyAria", { name: model.displayName })}
								variant="subtle"
								disabled={isActionPending || model.runtime.verifying}
								onClick={() => onVerify(model.modelName)}
							>
								<IconShieldCheck size={16} />
							</ActionIcon>
						</Tooltip>
					) : null}
					{model.runtime?.state === "Interrupted" && model.runtimeId !== STRATA_RUNTIME_ID ? (
						<Tooltip label={t("pages.models.local.actions.resume")} withArrow={true}>
							<ActionIcon
								aria-label={t("pages.models.local.actions.resumeAria", { name: model.displayName })}
								variant="subtle"
								disabled={isActionPending}
								onClick={() => onResumeDownload(model.modelName)}
							>
								<IconPlayerPlay size={16} />
							</ActionIcon>
						</Tooltip>
					) : null}
					{model.runtime === null || deletableStates.has(model.runtime.state) ? (
						<Tooltip label={t("pages.models.local.delete.title", "Delete model")} withArrow={true}>
							<ActionIcon
								aria-label={t("pages.models.local.actions.deleteAria", "Delete {{name}}", { name: model.displayName })}
								variant="subtle"
								color="red"
								disabled={isActionPending}
								onClick={() => onDelete(model.modelName)}
							>
								<IconTrash size={16} />
							</ActionIcon>
						</Tooltip>
					) : null}
				</>
			)}
		/>
	);
}

const stateColors: Readonly<Record<string, string>> = {
	Downloading: "blue",
	Interrupted: "yellow",
	Downloaded: "green",
	Missing: "red",
	Invalid: "red",
	Deleting: "gray",
};

// The model's runtime state, its verification on this node and the last failure. A runtime that offers a model only
// once verified (Strata and vLLM) says so on an unverified row; for the others the verification is an optional badge.
function RuntimeStateCell({ model }: { readonly model: InstalledModelRow }) {
	const { t } = useTranslation();
	const runtime = model.runtime;
	const local = model.runtimeId === STRATA_RUNTIME_ID;
	if (runtime === null) {
		return "—";
	}
	return (
		<Stack gap={4}>
			<Group gap={6}>
				<Badge color={stateColors[runtime.state] ?? "gray"} variant="light">
					{local && runtime.state === "Downloading"
						? t("pages.models.strata.preparing")
						: local && runtime.state === "Downloaded"
							? t("pages.models.strata.prepared")
							: t(`pages.models.local.states.${runtime.state}`, runtime.state)}
				</Badge>
				{runtime.verifying ? (
					<Group gap={4} wrap="nowrap">
						<Loader size={12} />
						<Text size="xs" role="status">
							{t("pages.models.local.verifying")}
						</Text>
					</Group>
				) : null}
				{!runtime.verifying && runtime.verified ? (
					<Badge color="green" variant="outline" leftSection={<IconShieldCheck size={12} />}>
						{t("pages.models.local.verified")}
					</Badge>
				) : null}
				{!runtime.verifying && runtime.verified && runtime.budgetSupported ? (
					<Badge color="teal" variant="light">
						{t("pages.models.local.budgetSupported")}
					</Badge>
				) : null}
				{!runtime.verifying && !runtime.verified && runtime.verificationRequired && runtime.state === "Downloaded" ? (
					<Badge color="yellow" variant="outline">
						{t("pages.models.local.verifyToUse")}
					</Badge>
				) : null}
			</Group>
			{!runtime.verifying && runtime.verified && runtime.verifiedAtUtc !== null ? (
				<Text size="xs" c="dimmed">
					{t("pages.models.local.verifiedAt", { time: formatTimestamp(runtime.verifiedAtUtc) })}
				</Text>
			) : null}
			{!local && runtime.state === "Downloading" && runtime.totalBytes ? (
				<Stack gap={2} data-testid={`model-download-progress-${model.modelName}`}>
					<Progress
						value={((runtime.downloadedBytes ?? 0) / runtime.totalBytes) * 100}
						size="sm"
						aria-label={t("pages.models.gguf.download.progressAriaLabel")}
					/>
					<Text size="xs" c="dimmed">
						{t("pages.models.local.downloadProgress", {
							done: formatBytes(runtime.downloadedBytes ?? 0),
							total: formatBytes(runtime.totalBytes),
						})}
					</Text>
				</Stack>
			) : null}
			{!runtime.verifying && runtime.lastFailure ? (
				<Text size="xs" c="red">
					{runtime.lastFailure}
				</Text>
			) : null}
		</Stack>
	);
}
