import { Button, Card, Group, Select, Stack, Text, Title } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import type { GetSwarmResponse } from "@/core/api/generated";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { SwarmStatus } from "@/features/swarms/components/SwarmStatus";
import type { SendCommand } from "@/features/swarms/models/SwarmModels";

interface Props {
	detail: GetSwarmResponse;
	busy: boolean;
	revisionId?: string;
	contentHash?: string;
	send: SendCommand;
}

export function SwarmKnowledge({ detail, revisionId, contentHash, busy, send }: Props) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const { state, knowledgeDestinations = [] } = detail;
	const [kind, setKind] = useState<string | null>(null);
	const [destination, setDestination] = useState<string | null>(null);
	const disabled = busy || ["Cancelled", "Running", "Pausing", "Waiting"].includes(state.status ?? "");
	const note = state.notes?.find((item) => item.revisionId === revisionId);
	const source = note && { revisionId: note.revisionId, kind: note.kind, contentHash: note.contentHash };
	const collectionId = destination && knowledgeDestinations.includes(destination) ? destination : null;
	const blocked = state.promotions?.some(
		(item) =>
			item.release.revisionId === revisionId &&
			item.release.collectionId === collectionId &&
			(item.status === "Indeterminate" || item.status === "Dispatching"),
	);
	const eligible = source && contentHash === source.contentHash && collectionId && !blocked && !disabled;
	const promote = async () => {
		if (!eligible || !source || !collectionId) {
			return;
		}
		const label = t("pages.swarms.knowledge.publish");
		if (
			await confirm({
				title: label,
				description: t("pages.swarms.knowledge.confirm", {
					revision: source.revisionId,
					collection: collectionId,
					digest: source.contentHash,
					workspace: state.title,
				}),
				confirmationText: label,
				cancellationText: t("pages.swarms.keep"),
			})
		) {
			send({ action: "Promote", knowledge: { ...source, collectionId, audience: "NodeKnowledge", retainCopy: true } }, () =>
				setDestination(null),
			);
		}
	};
	if (!revisionId && !state.notes?.length && !state.promotions?.length) {
		return null;
	}
	return (
		<Card withBorder={true}>
			<Stack gap="sm">
				<Title order={3} size="h4">
					{t("pages.swarms.knowledge.title")}
				</Title>
				<Text size="sm">{t("pages.swarms.knowledge.private")}</Text>
				{revisionId && !note && (
					<>
						<Select
							label={t("pages.swarms.knowledge.kind")}
							data={["Finding", "Hypothesis", "Decision"].map((value) => ({
								value,
								label: t(`pages.swarms.knowledge.${value}`, value),
							}))}
							value={kind}
							onChange={setKind}
						/>
						<Button
							variant="light"
							disabled={disabled || !kind || !contentHash}
							onClick={() => kind && contentHash && send({ action: "Remember", knowledge: { kind, revisionId, contentHash } })}
						>
							{t("pages.swarms.knowledge.mark")}
						</Button>
					</>
				)}
				{state.notes?.map((item) => (
					<Group key={item.revisionId}>
						<Text size="sm">
							{t(`pages.swarms.knowledge.${item.kind}`, item.kind)} · {item.revisionId}
						</Text>
						{item.withdrawn && <SwarmStatus status="Withdrawn" />}
					</Group>
				))}
				{note && !note.withdrawn && source && (
					<>
						<Button variant="subtle" disabled={busy} onClick={() => send({ action: "WithdrawNote", knowledge: source })}>
							{t("pages.swarms.knowledge.withdraw")}
						</Button>
						{knowledgeDestinations.length > 0 ? (
							<>
								<Text size="sm">{t("pages.swarms.knowledge.retention")}</Text>
								<Select
									label={t("pages.swarms.knowledge.collection")}
									value={collectionId}
									searchable={true}
									data={knowledgeDestinations}
									onChange={setDestination}
								/>
								<Button disabled={!eligible} onClick={promote}>
									{t("pages.swarms.knowledge.publish")}
								</Button>
							</>
						) : (
							<Text size="sm">{t("pages.swarms.knowledge.unavailable")}</Text>
						)}
					</>
				)}
				{state.promotions?.toReversed().map((item) => (
					<Stack key={item.id} gap="xs">
						<Text size="sm">
							{item.release.collectionId} · {item.release.revisionId}
						</Text>
						<Group>
							<SwarmStatus status={item.status} />
							{item.duplicate && <SwarmStatus status="Duplicate" />}
							{item.indexStatus && <SwarmStatus status={item.indexStatus} />}
						</Group>
						{item.documentId && <Text size="xs">{t("pages.swarms.knowledge.document", { id: item.documentId })}</Text>}
						{item.status === "Indeterminate" && (
							<Button
								disabled={busy}
								variant="light"
								onClick={async () => {
									const label = t("pages.swarms.effects.ReconcileAction");
									if (
										await confirm({
											title: label,
											description: t("pages.swarms.knowledge.review", { id: item.id, collection: item.release.collectionId }),
											confirmationText: label,
											cancellationText: t("pages.swarms.keep"),
										})
									) {
										send({ action: "ReconcilePromotion", promotionId: item.id });
									}
								}}
							>
								{t("pages.swarms.effects.ReconcileAction")}
							</Button>
						)}
					</Stack>
				))}
			</Stack>
		</Card>
	);
}
