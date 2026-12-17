import { Button, Card, Group, Select, SimpleGrid, Stack, Text, TextInput, Title } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import type { GetSwarmResponse } from "@/core/api/generated";
import {
	useWorkSession,
	useWorkSessionArtifacts,
	useWorkSessionCapability,
	useWorkSessionList,
} from "@/core/api/useWorkSessionFiles";
import { formatBytes } from "@/core/formatting/BytesFormatting";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { DeleteRevision, RevisionContent } from "@/features/swarms/components/SwarmBoard";
import { SwarmKnowledge } from "@/features/swarms/components/SwarmKnowledge";
import { canReceive, labelOf, type SendCommand, type SwarmTask } from "@/features/swarms/models/SwarmModels";
import { useSwarmArtifact } from "@/features/swarms/queries/useSwarms";

interface FileProps {
	detail: GetSwarmResponse;
	busy: boolean;
	send: SendCommand;
}

interface Choice {
	revision: NonNullable<SwarmTask["result"]>;
	author?: string;
	label: string;
}

export function SwarmFiles({ detail, busy, send }: FileProps) {
	const { t } = useTranslation();
	const { state, workspaceId } = detail;
	const { confirm } = useConfirm();
	const [selected, setSelected] = useState<string | null>(null);
	const [member, setMember] = useState<string | null>(null);
	const [sessionId, setSessionId] = useState<string | null>(null);
	const [artifactId, setArtifactId] = useState<string | null>(null);
	const [name, setName] = useState("");
	const enabled = useWorkSessionCapability().data?.enabled === true;
	const sessions = useWorkSessionList({ enabled });
	const session = useWorkSession(sessionId ?? undefined, { enabled });
	const artifacts = useWorkSessionArtifacts(sessionId ?? undefined, { enabled });
	const target = enabled && !session.isError && session.data?.id === sessionId ? session.data : undefined;
	const sources = target && !artifacts.isError ? (artifacts.data?.items.filter((item) => item.isValid) ?? []) : [];
	const source = sources.find((file) => file.id === artifactId);
	const choices: Choice[] = [
		...(state.files ?? []).map((file) => ({ revision: file.revision, label: file.name })),
		...state.tasks.flatMap((task) =>
			task.result ? [{ revision: task.result, author: task.participantId, label: labelOf(state, task.participantId) ?? "" }] : [],
		),
	].filter((item) => !item.revision.deleted);
	const current = choices.find((item) => item.revision.id === selected);
	const revision = current && !detail.restrictedRevisions?.includes(current.revision.id) ? current.revision : undefined;
	const content = useSwarmArtifact(workspaceId, revision?.id ?? "");
	const subscribed = state.subscriptions?.find(
		(item) => item.enabled && item.revisionId === selected && item.recipientId === member,
	);
	const shares = state.subscriptions?.filter((item) => item.enabled && item.revisionId) ?? [];
	const closed = state.status === "Cancelled";
	const copy = async (release: boolean) => {
		const hash = release ? content.data?.contentHash : source?.contentSha256;
		const id = release ? revision?.id : source?.id;
		if (!target || !hash || !id || busy || (release && (!detail.canRelease || content.isError))) {
			return;
		}
		const label = release ? name.trim() : source?.name;
		const action = t(release ? "pages.swarms.files.release" : "pages.swarms.files.import");
		if (
			await confirm({
				title: action,
				description: t(release ? "pages.swarms.files.releaseHint" : "pages.swarms.files.importHint", {
					name: label,
					session: target.title,
					id: target.id,
					digest: hash,
					workspace: state.title,
				}),
				confirmationText: action,
				cancellationText: t("pages.swarms.keep"),
			})
		) {
			send(
				{
					action: release ? "Release" : "Import",
					copy: {
						sessionId: target.id,
						sessionVersion: target.version,
						sourceId: id,
						contentHash: hash,
						audience: release ? "NodeOperators" : "PrivateWorkspace",
						...(release ? { name: name.trim() } : {}),
					},
				},
				() => {
					setName("");
					setArtifactId(null);
				},
			);
		}
	};
	return (
		<SimpleGrid cols={{ base: 1, lg: 2 }} spacing="md">
			<Card withBorder={true}>
				<Stack>
					<Title order={3} size="h4">
						{t("pages.swarms.files.revisions")}
					</Title>
					{choices.length === 0 && (
						<Text c="dimmed" size="sm">
							{t("pages.swarms.files.empty")}
						</Text>
					)}
					<Select
						label={t("pages.swarms.files.select")}
						value={current?.revision.id ?? null}
						searchable={true}
						data={choices.map((item) => ({
							value: item.revision.id,
							label: `#${item.revision.sequence} · ${item.label} · v${item.revision.number} · ${
								detail.restrictedRevisions?.includes(item.revision.id)
									? t("pages.swarms.files.restricted")
									: formatBytes(item.revision.sizeBytes)
							}`,
						}))}
						onChange={(value) => {
							setSelected(value);
							setMember(null);
						}}
					/>
					{revision && (
						<>
							<RevisionContent key={revision.id} workspaceId={workspaceId} revision={revision} />
							<Select
								label={t("pages.swarms.recipient")}
								value={member}
								data={state.participants
									.filter(
										(item) => !item.retired && !item.parentId && (!current?.author || canReceive(state, current.author, item.id)),
									)
									.map((item) => ({ label: item.label, value: item.id }))}
								onChange={setMember}
							/>
							<Text size="sm" c="dimmed">
								{t("pages.swarms.files.referenceHint")}
							</Text>
						</>
					)}
					{current && (
						<Group>
							{revision && (
								<Button
									variant="light"
									disabled={busy || !member || (closed && !subscribed)}
									onClick={() =>
										send({ action: subscribed ? "Unsubscribe" : "Subscribe", revisionId: revision.id, participantId: member })
									}
								>
									{t(subscribed ? "pages.swarms.files.revoke" : "pages.swarms.files.share")}
								</Button>
							)}
							<DeleteRevision revisionId={current.revision.id} busy={busy} send={send} onDeleted={() => setSelected(null)} />
						</Group>
					)}
					{shares.length > 0 && (
						<Stack gap="xs">
							<Title order={4} size="h5">
								{t("pages.swarms.files.shares")}
							</Title>
							{shares.map((share) => {
								const recipient = labelOf(state, share.recipientId) ?? share.recipientId;
								return (
									<Group key={share.id} justify="space-between">
										<Text size="sm" style={{ overflowWrap: "anywhere" }}>
											{recipient} · {share.revisionId}
										</Text>
										<Button
											variant="light"
											size="xs"
											disabled={busy}
											aria-label={t("pages.swarms.files.revokeShare", { recipient, id: share.revisionId })}
											onClick={() =>
												send({ action: "Unsubscribe", participantId: share.recipientId, revisionId: share.revisionId })
											}
										>
											{t("pages.swarms.files.revoke")}
										</Button>
									</Group>
								);
							})}
						</Stack>
					)}
				</Stack>
			</Card>
			<Card withBorder={true}>
				<Stack>
					<Title order={3} size="h4">
						{t("pages.swarms.files.sessions")}
					</Title>
					{!enabled || sessions.isError ? (
						<Text size="sm">{t("pages.swarms.files.unavailable")}</Text>
					) : (
						<>
							<Select
								label={t("pages.swarms.files.session")}
								value={sessionId}
								searchable={true}
								data={(sessions.data?.items ?? []).map((item) => ({
									label: `${item.title} · ${item.id.slice(0, 8)}`,
									value: item.id,
								}))}
								onChange={(value) => {
									setSessionId(value);
									setArtifactId(null);
									setName("");
								}}
							/>
							{(session.isError || artifacts.isError) && <Text size="sm">{t("pages.swarms.loadFailed")}</Text>}
							{target && (
								<>
									<Select
										label={t("pages.swarms.files.source")}
										value={artifactId}
										onChange={setArtifactId}
										data={sources.map((item) => ({ value: item.id, label: `${item.name} · ${formatBytes(item.sizeBytes)}` }))}
									/>
									<Button disabled={!source || busy || closed} onClick={() => copy(false)}>
										{t("pages.swarms.files.import")}
									</Button>
									{detail.canRelease && (
										<>
											<Text size="sm">{t("pages.swarms.files.audience")}</Text>
											<TextInput
												label={t("pages.swarms.files.name")}
												value={name}
												onChange={(event) => setName(event.currentTarget.value)}
												maxLength={120}
											/>
											<Button
												variant="light"
												disabled={
													busy ||
													closed ||
													!revision ||
													!content.data ||
													content.isError ||
													!name.trim() ||
													!["Paused", "Draft"].includes(target.status)
												}
												onClick={() => copy(true)}
											>
												{t("pages.swarms.files.release")}
											</Button>
										</>
									)}
								</>
							)}
						</>
					)}
					{state.releases?.map((item) => (
						<Text key={item.sequence} size="sm">
							{t("pages.swarms.files.retained", { name: item.name, session: item.sessionId })}
						</Text>
					))}
				</Stack>
			</Card>
			<SwarmKnowledge
				key={revision?.id ?? "none"}
				detail={detail}
				busy={busy}
				send={send}
				revisionId={current?.author ? revision?.id : undefined}
				contentHash={content.isError ? undefined : content.data?.contentHash}
			/>
		</SimpleGrid>
	);
}
