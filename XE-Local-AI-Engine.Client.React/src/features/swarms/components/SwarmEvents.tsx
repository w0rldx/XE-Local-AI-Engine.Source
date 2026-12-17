import { Button, Group, Loader, Paper, Stack, Text } from "@mantine/core";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { labelOf, type SwarmState } from "@/features/swarms/models/SwarmModels";
import { useSwarmEvents } from "@/features/swarms/queries/useSwarms";

export function SwarmEvents({ state, workspaceId, version }: { state: SwarmState; workspaceId: string; version: number }) {
	const { t } = useTranslation();
	const { events, isPending, error, older, newer } = useSwarmEvents(workspaceId, version);
	if (error) {
		return <InlineErrorAlert message={apiErrorMessage(error, t("pages.swarms.loadFailed"))} />;
	}
	return (
		<Paper withBorder={true} p="md">
			<Stack gap="sm">
				{isPending && <Loader aria-label={t("pages.swarms.loading")} size="sm" />}
				{events.map((event) => (
					<Group key={event.sequence} justify="space-between">
						<Group gap="sm">
							<Text c="dimmed" size="sm">
								#{event.sequence}
							</Text>
							<Text size="sm" fw={600}>
								{t(`pages.swarms.event.${event.kind}`, event.kind)}
							</Text>
							<Text size="sm">{labelOf(state, event.participantId)}</Text>
						</Group>
						<Text c="dimmed" size="xs">
							{formatTimestamp(event.occurredAtUtc)}
						</Text>
					</Group>
				))}
				<Group justify="space-between">
					<Button variant="default" disabled={!older} onClick={older}>
						{t("pages.swarms.rounds.older")}
					</Button>
					<Button variant="default" disabled={!newer} onClick={newer}>
						{t("pages.swarms.rounds.newer")}
					</Button>
				</Group>
			</Stack>
		</Paper>
	);
}
