import { Alert, Badge, Button, Card, Group, Loader, SimpleGrid, Skeleton, Stack, Text, VisuallyHidden } from "@mantine/core";
import { IconBriefcase, IconPlus } from "@tabler/icons-react";
import { useNavigate } from "@tanstack/react-router";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { useWorkSessionCapability, useWorkSessionList } from "@/core/api/useWorkSessionFiles";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { PageHeader } from "@/core/ui/components/PageHeader/PageHeader";
import { PageShell } from "@/core/ui/components/PageShell/PageShell";
import { CreateWorkSessionDialog } from "@/features/workSessions/components/CreateWorkSessionDialog";
import { WorkSessionStatusBadge } from "@/features/workSessions/components/WorkSessionStatusBadge";
import { WorkSessionsDisabledAlert } from "@/features/workSessions/components/WorkSessionsDisabledAlert";
import { useWorkSessionAgentOptions } from "@/features/workSessions/hooks/useWorkSessionAgentOptions";
import { toWorkSessionKind, toWorkSessionStatus } from "@/features/workSessions/models/WorkSessionModels";
import { useCreateWorkSession } from "@/features/workSessions/queries/useWorkSessions";

export function WorkSessionsPage() {
	const { t } = useTranslation();
	const navigate = useNavigate();
	const [dialogOpened, setDialogOpened] = useState(false);
	// The node's own WorkSessions:Enabled switch. It ships ON, but an operator can turn it off — and then the whole
	// family 404s with an empty body, which the list below would render as "could not load". This read is what tells
	// the two apart; the list is gated on it so a disabled node fires no doomed request.
	const capabilityQuery = useWorkSessionCapability();
	const workSessionsEnabled = capabilityQuery.data?.enabled === true;
	const listQuery = useWorkSessionList({ enabled: workSessionsEnabled });
	const createMutation = useCreateWorkSession();
	const { options: agentOptions } = useWorkSessionAgentOptions();

	const sessions = listQuery.data?.items ?? [];
	// The capability branches render no PageHeader, so they carry the page's h1 themselves.
	const fallbackHeading = <VisuallyHidden component="h1">{t("pages.workSessions.title", "Work Sessions")}</VisuallyHidden>;

	if (capabilityQuery.isLoading) {
		return (
			<PageShell>
				{fallbackHeading}
				<Group gap="sm">
					<Loader size="sm" />
					<Text c="dimmed">{t("pages.workSessions.loading.capability", "Checking whether work sessions are available")}</Text>
				</Group>
			</PageShell>
		);
	}

	// One branch for both halves; the alert itself is shared with the detail page, which is reachable on a disabled
	// node by a bookmark and must say the same thing.
	if (capabilityQuery.error || !workSessionsEnabled) {
		return (
			<PageShell>
				{fallbackHeading}
				<WorkSessionsDisabledAlert error={capabilityQuery.error} />
			</PageShell>
		);
	}

	return (
		<PageShell data-testid="work-sessions-page">
			<PageHeader
				title={t("pages.workSessions.title", "Work Sessions")}
				icon={<IconBriefcase size={24} />}
				subtitle={t("pages.workSessions.subtitle", "Long-running agent work with its own plan, findings and artifacts.")}
				actions={
					<Button leftSection={<IconPlus size={16} />} onClick={() => setDialogOpened(true)} data-testid="work-sessions-create">
						{t("pages.workSessions.create.open", "New work session")}
					</Button>
				}
			/>

			{listQuery.isPending ? (
				<SimpleGrid cols={{ base: 1, sm: 2, lg: 3 }} data-testid="work-sessions-loading">
					<Skeleton height={120} radius="md" />
					<Skeleton height={120} radius="md" />
					<Skeleton height={120} radius="md" />
				</SimpleGrid>
			) : listQuery.isError ? (
				<InlineErrorAlert
					message={apiErrorMessage(listQuery.error, t("pages.workSessions.loadFailed", "Could not load work sessions."))}
					variant="light"
					data-testid="work-sessions-error"
				>
					<Button
						size="xs"
						variant="light"
						onClick={() => {
							listQuery.refetch().catch(() => undefined);
						}}
						data-testid="work-sessions-retry"
					>
						{t("pages.workSessions.retry", "Retry")}
					</Button>
				</InlineErrorAlert>
			) : sessions.length === 0 ? (
				<Alert color="blue" variant="light" data-testid="work-sessions-empty">
					<Stack gap="sm" align="flex-start">
						<Text size="sm">
							{t(
								"pages.workSessions.empty",
								"No work sessions yet. Give an agent an objective and it will plan and run the work.",
							)}
						</Text>
						<Button size="xs" onClick={() => setDialogOpened(true)} data-testid="work-sessions-empty-create">
							{t("pages.workSessions.create.first", "Create your first work session")}
						</Button>
					</Stack>
				</Alert>
			) : (
				<SimpleGrid cols={{ base: 1, sm: 2, lg: 3 }} data-testid="work-sessions-list">
					{sessions.map((session) => (
						// The card IS the control: opening the session is the only thing a row does, and nothing
						// interactive nests inside it, so it can be a real button and reach the keyboard.
						<Card
							key={session.id}
							component="button"
							type="button"
							withBorder={true}
							padding="md"
							ta="left"
							w="100%"
							data-testid={`work-session-card-${session.id}`}
							onClick={() => {
								navigate({ to: "/work-sessions/$sessionId", params: { sessionId: session.id ?? "" } });
							}}
							style={{ cursor: "pointer" }}
						>
							<Stack gap="xs">
								<Text fw={600} lineClamp={2} title={session.title ?? undefined}>
									{session.title}
								</Text>
								<Group gap="xs" wrap="wrap">
									<WorkSessionStatusBadge
										status={toWorkSessionStatus(session.status)}
										testId={`work-session-card-status-${session.id}`}
									/>
									<Badge size="sm" variant="light" color="gray">
										{t(`pages.workSessions.kind.${toWorkSessionKind(session.kind)}`, session.kind ?? "")}
									</Badge>
								</Group>
								<Text size="xs" c="dimmed">
									{t("pages.workSessions.card.meta", "{{steps}} steps · updated {{updated}}", {
										steps: session.stepCount ?? 0,
										updated: formatTimestamp(session.updatedAtUtc),
									})}
								</Text>
							</Stack>
						</Card>
					))}
				</SimpleGrid>
			)}

			<CreateWorkSessionDialog
				opened={dialogOpened}
				agentOptions={agentOptions}
				isSubmitting={createMutation.isPending}
				errorMessage={
					createMutation.isError
						? apiErrorMessage(createMutation.error, t("pages.workSessions.create.failed", "Could not create the work session."))
						: undefined
				}
				onClose={() => {
					createMutation.reset();
					setDialogOpened(false);
				}}
				onSubmit={(values) => {
					createMutation.mutate(
						{ body: values },
						{
							onSuccess: (created) => {
								setDialogOpened(false);
								navigate({ to: "/work-sessions/$sessionId", params: { sessionId: created.id ?? "" } });
							},
						},
					);
				}}
			/>
		</PageShell>
	);
}
