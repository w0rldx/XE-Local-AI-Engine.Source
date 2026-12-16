import { Group, Paper, SimpleGrid, Stack, Text } from "@mantine/core";
import { useTranslation } from "react-i18next";

import type { GetSwarmResponse } from "@/core/api/generated";
import { formatBytes } from "@/core/formatting/BytesFormatting";
import { useRunningModels } from "@/core/loaded-models/queries/useRunningModels";
import { useRuntimeResources } from "@/core/runtime/useRuntimeResources";

interface Props {
	detail: GetSwarmResponse;
	activePreviews: number;
	capacity?: number | null;
}

export function SwarmResources({ detail, activePreviews, capacity }: Props) {
	const { t } = useTranslation();
	const sample = useRuntimeResources();
	const running = useRunningModels();
	const resources = sample.isError ? undefined : sample.data;
	const unavailable = t("pages.swarms.unavailable");
	const total = capacity ?? detail.totalSwarmSlots;
	const active = activePreviews > 0 ? Math.max(activePreviews, detail.activeSwarmSlots ?? 0) : detail.activeSwarmSlots;
	const tasks = detail.state.tasks;
	const models = running.isError ? undefined : running.data;
	return (
		<Paper withBorder={true} p="sm" component="section" aria-label={t("pages.swarms.resources")}>
			<Stack gap="xs">
				<Group justify="space-between">
					<Text fw={600} size="sm">
						{t("pages.swarms.resources")}
					</Text>
					<Text size="sm">
						{t("pages.swarms.load", {
							active: tasks.filter((task) => task.status === "Running").length,
							waiting: tasks.filter((task) => task.status === "Queued" || task.status === "Ready").length,
						})}
					</Text>
				</Group>
				<SimpleGrid cols={{ base: 1, sm: 2, lg: 3 }} spacing="xs">
					<Text size="sm">
						{total == null || active == null
							? unavailable
							: total === 0
								? t("pages.swarms.serial")
								: t("pages.swarms.slots", { active, total, free: Math.max(0, total - active) })}
					</Text>
					<Text size="sm">
						{t("pages.swarms.ram", {
							usage: resources?.ram.totalBytes
								? `${formatBytes(resources.ram.usedBytes)} / ${formatBytes(resources.ram.totalBytes)}`
								: unavailable,
						})}
					</Text>
					{resources?.gpus.length ? (
						resources.gpus.map((gpu) => (
							<Text size="sm" key={gpu.index}>
								{t("pages.swarms.gpu", {
									index: gpu.index,
									usage: gpu.utilizationPercent == null ? unavailable : `${gpu.utilizationPercent}%`,
									used: formatBytes(gpu.usedBytes),
									total: formatBytes(gpu.totalBytes),
								})}
							</Text>
						))
					) : (
						<Text size="sm">{t("pages.swarms.noGpu")}</Text>
					)}
				</SimpleGrid>
				<Text size="xs" c="dimmed">
					{t("pages.swarms.resident", {
						models:
							models
								?.map((entry) => (entry.isBusy ? t("pages.swarms.busyModel", { model: entry.modelName }) : entry.modelName))
								.join(", ") || (models ? t("pages.swarms.noModels") : unavailable),
					})}
				</Text>
			</Stack>
		</Paper>
	);
}
