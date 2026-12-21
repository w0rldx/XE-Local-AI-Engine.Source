import { Button, Code, Group, Loader, Paper, Stack, Text } from "@mantine/core";
import { IconLayersIntersect } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";

import type {
	XeLocalAiEngineClientEndpointsRuntimesV1AddRuntimeModelRequest as AddRequest,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeLocalPreparationResponse as Preparation,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeModelListResponse as RuntimeModels,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
} from "@/core/api/generated";
import { formatBytes } from "@/core/formatting/BytesFormatting";
import { STRATA_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { runtimeAvailability } from "@/core/runtimes/models/RuntimeAvailability";
import { ButtonLink } from "@/core/ui/components/ButtonLink/ButtonLink";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { SectionCard } from "@/core/ui/components/SectionCard/SectionCard";
import { useConfirm } from "@/core/ui/hooks/useConfirm";

interface Props {
	readonly runtime: Runtime;
	readonly models: RuntimeModels;
	readonly onAdd: (request: AddRequest) => void;
	readonly onCancel: (modelId: string) => void;
	readonly pending: boolean;
}

const prefix = "pages.models.strata";

export function StrataPreparationPanel({ runtime, models, onAdd, onCancel, pending }: Props) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const state = runtimeAvailability(runtime);
	const originals = models.localPreparations.filter((row) => row.runtimeId === STRATA_RUNTIME_ID);
	const server = runtime.setup?.server;
	if (state === "unsupported" || (state === "setup" && originals.length === 0)) {
		return null;
	}
	const rows = models.models.filter((row) => row.runtimeId === STRATA_RUNTIME_ID);
	const visible = originals
		.map((item) => ({ item, row: rows.find((candidate) => candidate.artifactKey === item.artifactKey) }))
		.filter(({ row }) => row?.state !== "Downloaded" && row?.state !== "Deleting");
	if (originals.length > 0 && visible.length === 0 && !server?.lastFailure) {
		return null;
	}
	const ready = state === "ready";
	const busy = rows.some((row) => row.state === "Downloading" || row.verification?.running);
	const prepare = async (item: Preparation) => {
		if (!item.manifestDigest) {
			return;
		}
		const accepted = await confirm({
			title: t(`${prefix}.confirmTitle`),
			description: t(item.prepared ? `${prefix}.confirmReuse` : `${prefix}.confirmPrepare`, {
				model: item.sourceArtifactKey,
				size: formatBytes(item.derivedBytes),
				space: formatBytes(item.requiredFreeBytes),
			}),
			confirmationText: t(item.prepared ? `${prefix}.reuse` : `${prefix}.prepare`),
			cancellationText: t("common.cancel"),
		});
		if (accepted) {
			onAdd({
				runtimeId: item.runtimeId,
				sourceArtifactKey: item.sourceArtifactKey,
				manifestDigest: item.manifestDigest,
				confirmedDerivedBytes: item.derivedBytes,
			});
		}
	};
	return (
		<SectionCard title={t(`${prefix}.title`)} icon={<IconLayersIntersect size={22} />}>
			<Stack gap="sm">
				<Group justify="space-between">
					<Text size="sm">{t(`${prefix}.description`)}</Text>
					<ButtonLink to="/node-settings" search={{ section: "runtimes" }} variant="subtle" size="xs">
						{t(ready ? `${prefix}.manage` : "pages.models.runtimes.setUpInSettings")}
					</ButtonLink>
				</Group>
				{server?.lastFailure ? <InlineErrorAlert message={server.lastFailure} /> : null}
				{originals.length === 0 ? (
					<Text size="sm" c="dimmed">
						{t(`${prefix}.empty`)}
					</Text>
				) : null}
				{visible.map(({ item, row }) => {
					const active = row?.state === "Downloading";
					const phase = server?.routingModelId === row?.routingModelId && server?.phase ? server.phase : "Preparing";
					return (
						<Paper key={item.sourceArtifactKey} withBorder={true} p="sm" radius="md">
							<Group justify="space-between" align="center">
								<Stack gap={4} style={{ minWidth: 0, overflowWrap: "anywhere" }}>
									<Text size="sm" fw={600}>
										{item.sourceArtifactKey}
									</Text>
									<Text size="sm">
										{t(item.prepared ? `${prefix}.reuseSize` : `${prefix}.size`, {
											size: formatBytes(item.derivedBytes),
											space: formatBytes(item.requiredFreeBytes),
										})}
									</Text>
									<details>
										<summary>{t(`${prefix}.digest`)}</summary>
										<Code>{item.sourceSha256}</Code>
									</details>
								</Stack>
								{active ? (
									<Group gap="xs">
										<Loader size="xs" />
										<Text size="sm" role="status">
											{t(`pages.nodeSettings.runtimeCards.server.phases.${phase}`, { defaultValue: phase })}
										</Text>
										<Button variant="light" color="red" size="xs" disabled={pending} onClick={() => onCancel(row.routingModelId)}>
											{t("common.cancel")}
										</Button>
									</Group>
								) : ready ? (
									<Button
										variant="light"
										size="xs"
										disabled={pending || busy || !item.manifestDigest}
										onClick={() => prepare(item)}
									>
										{t(item.prepared ? `${prefix}.reuse` : `${prefix}.prepare`)}
									</Button>
								) : null}
							</Group>
						</Paper>
					);
				})}
			</Stack>
		</SectionCard>
	);
}
