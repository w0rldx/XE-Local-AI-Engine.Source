import { ActionIcon, Box, Button, Card, Group, SimpleGrid, Stack, Text, Title } from "@mantine/core";
import { useId, useState } from "react";
import { useTranslation } from "react-i18next";

import type { GetSwarmResponse } from "@/core/api/generated";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";
import { SwarmStatus } from "@/features/swarms/components/SwarmStatus";
import { allTasks, canReceive, deliveryAllowed, labelOf } from "@/features/swarms/models/SwarmModels";

export function SwarmConnections({ detail }: { detail: GetSwarmResponse }) {
	const { t } = useTranslation();
	const { state, restrictedRevisions = [] } = detail;
	const marker = useId();
	const [selected, select] = useState<string | null>(null);
	const nodes = state.participants.map((member, index) => {
		const angle = (2 * Math.PI * index) / state.participants.length - Math.PI / 2;
		const radius = state.participants.length === 1 ? 0 : 37;
		return { ...member, index, x: 50 + radius * Math.cos(angle), y: 50 + radius * Math.sin(angle) };
	});
	const member = nodes.find((node) => node.id === selected);
	const edges = nodes.flatMap((source) =>
		nodes.flatMap((target) => {
			if (source === target || (member && source !== member && target !== member) || !canReceive(state, source.id, target.id)) {
				return [];
			}
			const count = state.deliveries?.filter(
				(item) =>
					item.senderId === source.id && item.recipientId === target.id && deliveryAllowed(state, item, restrictedRevisions),
			).length;
			if (!count) {
				return [];
			}
			const dx = target.x - source.x;
			const dy = target.y - source.y;
			const length = Math.hypot(dx, dy);
			const x = target.x - (12 * dx) / length;
			const y = target.y - (12 * dy) / length;
			const path = `M${source.x},${source.y} Q${(source.x + x) / 2 - dy / 6},${(source.y + y) / 2 + dx / 6} ${x},${y}`;
			return [{ id: `${source.id}-${target.id}`, source, target, count, path }];
		}),
	);
	const tasks = state.tasks.filter((item) => !member || item.participantId === member.id);
	return (
		<SimpleGrid cols={{ base: 1, md: 2 }}>
			<Card withBorder={true}>
				<Stack>
					<Title order={3} size="h4">
						{t("pages.swarms.network.flow")}
					</Title>
					<Text size="sm" c="dimmed">
						{t("pages.swarms.network.help")}
					</Text>
					<Box pos="relative" w="100%" maw={320} mx="auto" style={{ aspectRatio: "1" }}>
						<svg aria-hidden="true" width="100%" height="100%" viewBox="0 0 100 100">
							<defs>
								<marker id={marker} markerWidth="6" markerHeight="6" refX="5" refY="3" orient="auto">
									<path d="M0,0 L6,3 L0,6 Z" fill="currentColor" />
								</marker>
							</defs>
							{edges.map((edge) => (
								<path
									key={edge.id}
									d={edge.path}
									fill="none"
									stroke="currentColor"
									strokeWidth={0.85}
									markerEnd={`url(#${marker})`}
								/>
							))}
						</svg>
						{nodes.map((node) => (
							<ActionIcon
								key={node.id}
								size="lg"
								radius="xl"
								pos="absolute"
								style={{ top: `${node.y}%`, left: `${node.x}%`, transform: "translate(-50%, -50%)" }}
								aria-label={t("pages.swarms.network.inspect", { name: node.label })}
								aria-pressed={node.id === selected}
								variant={node.id === selected ? "filled" : "default"}
								onClick={() => select(node.id === selected ? null : node.id)}
							>
								{node.index + 1}
							</ActionIcon>
						))}
					</Box>
					<Group gap="xs">
						{nodes.map((node) => (
							<Button
								key={node.id}
								variant={node.id === selected ? "light" : "subtle"}
								size="compact-sm"
								aria-pressed={selected === node.id}
								onClick={() => select(node.id === selected ? null : node.id)}
							>
								{node.index + 1}. {node.label}
							</Button>
						))}
					</Group>
					{edges.length > 0 ? (
						<ul aria-label={t("pages.swarms.network.flow")}>
							{edges.map((edge) => (
								<li key={edge.id}>
									{t("pages.swarms.network.edge", {
										source: edge.source.label,
										target: edge.target.label,
										count: edge.count,
									})}
								</li>
							))}
						</ul>
					) : (
						<Text size="sm">{t("pages.swarms.network.empty")}</Text>
					)}
				</Stack>
			</Card>
			<Card withBorder={true}>
				<Stack>
					<Title order={3} size="h4">
						{member?.label ?? t("pages.swarms.network.context")}
					</Title>
					{member && (
						<>
							<Text>{member.objective}</Text>
							<Text size="sm">
								{t("pages.swarms.network.binding", {
									version: member.definitionVersion,
									model: withoutRuntimeScheme(member.model ?? state.model),
								})}
							</Text>
						</>
					)}
					{tasks.map((task) => {
						const references = [...task.inputTaskIds, ...(task.historyTaskIds ?? [])]
							.map((id) => allTasks(state).find((source) => source.id === id)?.result)
							.filter((revision) => revision && !revision.deleted && !restrictedRevisions.includes(revision.id))
							.map((revision) => `#${revision?.sequence}`);
						const deliveries =
							state.deliveries
								?.filter((item) => task.deliveryIds?.includes(item.id) && deliveryAllowed(state, item, restrictedRevisions))
								.map((item) => `#${item.sequence}`) ?? [];
						return (
							<Stack key={task.id} gap={3}>
								<Group justify="space-between">
									<Text fw={600}>{labelOf(state, task.participantId)}</Text>
									<SwarmStatus status={task.status} />
								</Group>
								<Text size="sm">{task.instruction}</Text>
								{task.waitFor && (
									<Text size="sm">
										{t("pages.swarms.network.trigger", {
											topic: t(`pages.swarms.exchange.${task.waitFor.kind}`, task.waitFor.kind),
											key: task.waitFor.key ?? "",
										})}
									</Text>
								)}
								<Text size="xs" c="dimmed">
									{t("pages.swarms.network.references", {
										items: [...new Set([...references, ...deliveries])].join(", ") || t("pages.swarms.network.none"),
									})}
								</Text>
							</Stack>
						);
					})}
				</Stack>
			</Card>
		</SimpleGrid>
	);
}
