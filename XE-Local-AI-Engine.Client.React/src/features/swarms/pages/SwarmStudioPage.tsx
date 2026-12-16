import { Button, Card, Group, Loader, SimpleGrid, Stack, Text, Title } from "@mantine/core";
import { IconArrowLeft, IconPlus, IconUsersGroup } from "@tabler/icons-react";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { PageHeader } from "@/core/ui/components/PageHeader/PageHeader";
import { PageShell } from "@/core/ui/components/PageShell/PageShell";
import { SwarmSetup } from "@/features/swarms/components/SwarmSetup";
import { SwarmStatus } from "@/features/swarms/components/SwarmStatus";
import { SwarmWorkspace } from "@/features/swarms/components/SwarmWorkspace";
import { useSwarmList } from "@/features/swarms/queries/useSwarms";

interface StudioProps {
	workspaceId?: string;
	onSelect: (id?: string) => void;
}

export function SwarmStudioPage({ workspaceId, onSelect }: StudioProps) {
	const { t } = useTranslation();
	const [creating, setCreating] = useState(false);
	return (
		<PageShell>
			<PageHeader
				title={t("pages.swarms.title")}
				subtitle={t("pages.swarms.subtitle")}
				icon={<IconUsersGroup size={24} />}
				actions={
					workspaceId || creating ? (
						<Button
							variant="default"
							leftSection={<IconArrowLeft size={16} />}
							onClick={() => (workspaceId ? onSelect() : setCreating(false))}
						>
							{t("pages.swarms.back")}
						</Button>
					) : (
						<Button leftSection={<IconPlus size={16} />} onClick={() => setCreating(true)}>
							{t("pages.swarms.new")}
						</Button>
					)
				}
			/>
			{workspaceId ? (
				<SwarmWorkspace key={workspaceId} workspaceId={workspaceId} />
			) : creating ? (
				<SwarmSetup
					onCreated={(id) => {
						setCreating(false);
						onSelect(id);
					}}
				/>
			) : (
				<SwarmList onSelect={onSelect} />
			)}
		</PageShell>
	);
}

function SwarmList({ onSelect }: Pick<StudioProps, "onSelect">) {
	const { t } = useTranslation();
	const [offset, setOffset] = useState(0);
	const list = useSwarmList(offset);
	if (list.isPending) {
		return <Loader aria-label={t("pages.swarms.loading")} />;
	}
	if (list.isError) {
		return (
			<InlineErrorAlert message={apiErrorMessage(list.error, t("pages.swarms.loadFailed"))}>
				<Button variant="light" onClick={() => list.refetch().catch(() => undefined)}>
					{t("pages.swarms.retry")}
				</Button>
			</InlineErrorAlert>
		);
	}
	const items = list.data.workspaces;
	return (
		<Stack>
			{items.length === 0 && (
				<Card withBorder={true}>
					<Title order={2} size="h4">
						{t("pages.swarms.empty")}
					</Title>
					<Text c="dimmed" mt="xs" size="sm">
						{t("pages.swarms.emptyHint")}
					</Text>
				</Card>
			)}
			<SimpleGrid cols={{ base: 1, sm: 2, lg: 3 }}>
				{items.map((item) => (
					<Card key={item.workspaceId} withBorder={true}>
						<Stack gap="sm" h="100%" justify="space-between">
							<Group justify="space-between">
								<Title order={2} size="h4" style={{ overflowWrap: "anywhere" }}>
									{item.title}
								</Title>
								<SwarmStatus status={item.status} />
							</Group>
							<Text c="dimmed" size="sm">
								{formatTimestamp(item.updatedAtUtc)}
							</Text>
							<Button
								variant="light"
								onClick={() => onSelect(item.workspaceId)}
								aria-label={t("pages.swarms.openNamed", { title: item.title })}
							>
								{t("pages.swarms.open")}
							</Button>
						</Stack>
					</Card>
				))}
			</SimpleGrid>
			<Group justify="flex-end">
				{offset > 0 && (
					<Button variant="default" onClick={() => setOffset(offset - 20)}>
						{t("pages.swarms.previous")}
					</Button>
				)}
				{items.length === 20 && (
					<Button variant="default" onClick={() => setOffset(offset + 20)}>
						{t("pages.swarms.next")}
					</Button>
				)}
			</Group>
		</Stack>
	);
}
