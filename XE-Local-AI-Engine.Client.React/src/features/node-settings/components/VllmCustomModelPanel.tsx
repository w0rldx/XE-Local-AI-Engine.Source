import { Alert, Anchor, Badge, Button, Group, Loader, Stack, Text, TextInput } from "@mantine/core";
import { IconAlertTriangle, IconArrowLeft, IconSearch } from "@tabler/icons-react";
import { type FormEvent, useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type { XeLocalAiEngineClientEndpointsVllmV1VllmGpuResponse as VllmGpu } from "@/core/api/generated";
import { formatCount } from "@/core/formatting/NumberFormatting";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { ResponsiveTable } from "@/core/ui/components/ResponsiveTable/ResponsiveTable";
import { VllmCustomModelReport } from "@/features/node-settings/components/VllmCustomModelReport";
import { useInspectVllmCustomModel, useSearchVllmCustomModels } from "@/features/node-settings/queries/useVllm";

const translationPrefix = "pages.nodeSettings.vllm.custom";
// The live steps of the round ran on Blackwell; below it the load test is the only evidence (operator decision).
const validatedComputeCapability = 12;

interface VllmCustomModelPanelProps {
	readonly gpu: VllmGpu | null | undefined;
	/** The display name of a model already on the card, for the "already added" and "in the catalog" notes. */
	readonly modelName: (id: string) => string;
	/** Closes the panel and brings the named row into view. */
	readonly onShowModel: (id: string) => void;
	/** Called once an add started its download. */
	readonly onAdded: () => void;
}

/**
 * Search the Hub's public safetensors text-generation repos, or paste a repo id; either runs the node's pre-check, whose
 * report the operator adds from. A repo already added or in the catalog points at its row instead of the form.
 */
export function VllmCustomModelPanel({ gpu, modelName, onShowModel, onAdded }: VllmCustomModelPanelProps) {
	const { t } = useTranslation();
	const [searchInput, setSearchInput] = useState("");
	const [committedQuery, setCommittedQuery] = useState("");
	const [repoInput, setRepoInput] = useState("");
	const search = useSearchVllmCustomModels(committedQuery);
	const inspect = useInspectVllmCustomModel();
	const report = inspect.data;
	const existingId = report?.alreadyAddedId ?? report?.inCatalogId ?? null;

	const onSearch = (event: FormEvent): void => {
		event.preventDefault();
		inspect.reset();
		setCommittedQuery(searchInput.trim());
	};
	const check = (repoId: string): void => inspect.mutate({ body: { repoId } });
	const onCheck = (event: FormEvent): void => {
		event.preventDefault();
		check(repoInput.trim());
	};

	return (
		<Stack gap="md" data-testid="vllm-custom-panel">
			<Text size="sm" c="dimmed">
				{t(`${translationPrefix}.description`)}
			</Text>
			{gpu && Number.parseFloat(gpu.computeCapability) < validatedComputeCapability ? (
				<Alert color="yellow" data-testid="vllm-custom-not-validated">
					{t(`${translationPrefix}.notValidated`)}
				</Alert>
			) : null}

			<form onSubmit={onSearch}>
				<Group gap="sm" align="flex-end">
					<TextInput
						style={{ flex: 1 }}
						label={t(`${translationPrefix}.searchLabel`)}
						placeholder={t(`${translationPrefix}.searchPlaceholder`)}
						value={searchInput}
						onChange={(event) => setSearchInput(event.currentTarget.value)}
					/>
					<Button
						type="submit"
						leftSection={<IconSearch size={16} />}
						loading={search.isFetching}
						disabled={searchInput.trim().length === 0}
					>
						{t(`${translationPrefix}.search`)}
					</Button>
				</Group>
			</form>
			<form onSubmit={onCheck}>
				<Group gap="sm" align="flex-end">
					<TextInput
						style={{ flex: 1 }}
						label={t(`${translationPrefix}.pasteLabel`)}
						placeholder={t(`${translationPrefix}.pastePlaceholder`)}
						value={repoInput}
						onChange={(event) => setRepoInput(event.currentTarget.value)}
					/>
					<Button type="submit" variant="light" disabled={repoInput.trim().length === 0 || inspect.isPending}>
						{t(`${translationPrefix}.check`)}
					</Button>
				</Group>
			</form>

			{search.error ? <InlineErrorAlert message={apiErrorMessage(search.error, t(`${translationPrefix}.searchError`))} /> : null}

			{inspect.isPending ? (
				<Group gap="sm" role="status" aria-live="polite">
					<Loader size="sm" />
					<Text c="dimmed">{t(`${translationPrefix}.inspecting`)}</Text>
				</Group>
			) : inspect.error ? (
				<InlineErrorAlert message={apiErrorMessage(inspect.error, t(`${translationPrefix}.inspectError`))} />
			) : report ? (
				<Stack gap="sm">
					<Group>
						<Button size="xs" variant="subtle" leftSection={<IconArrowLeft size={14} />} onClick={() => inspect.reset()}>
							{t(`${translationPrefix}.back`)}
						</Button>
					</Group>
					{existingId ? (
						<Alert color="blue" data-testid="vllm-custom-existing">
							<Stack gap="xs" align="flex-start">
								<Text size="sm">
									{t(`${translationPrefix}.${report.alreadyAddedId ? "alreadyAdded" : "inCatalog"}`, {
										model: modelName(existingId),
									})}
								</Text>
								<Button size="xs" variant="light" onClick={() => onShowModel(existingId)}>
									{t(`${translationPrefix}.showModel`)}
								</Button>
							</Stack>
						</Alert>
					) : (
						<VllmCustomModelReport key={`${report.repoId}@${report.revision}`} report={report} onDone={onAdded} />
					)}
				</Stack>
			) : !search.data || search.data.items.length === 0 ? (
				search.isSuccess && !search.isFetching ? (
					<Text c="dimmed">{t(`${translationPrefix}.empty`)}</Text>
				) : null
			) : (
				<ResponsiveTable
					rows={search.data.items}
					rowKey={(hit) => hit.repoId}
					rowTestId={(hit) => `vllm-custom-hit-${hit.repoId}`}
					minWidth={720}
					columns={[
						{
							key: "repo",
							header: t(`${translationPrefix}.columns.repo`),
							primary: true,
							cell: (hit) => (
								<Group gap="xs">
									<Anchor
										href={`https://huggingface.co/${hit.repoId}`}
										target="_blank"
										rel="noopener noreferrer"
										size="sm"
										fw={500}
										style={{ wordBreak: "break-word" }}
									>
										{hit.repoId}
									</Anchor>
									{hit.isGated ? (
										<Badge color="yellow" variant="light" size="sm">
											{t(`${translationPrefix}.gated`)}
										</Badge>
									) : null}
									{hit.isTrustedPublisher ? null : (
										<Badge color="orange" variant="light" size="sm" leftSection={<IconAlertTriangle size={12} />}>
											{t(`${translationPrefix}.untrustedPublisher`)}
										</Badge>
									)}
								</Group>
							),
						},
						{ key: "downloads", header: t(`${translationPrefix}.columns.downloads`), cell: (hit) => formatCount(hit.downloads) },
						{ key: "likes", header: t(`${translationPrefix}.columns.likes`), cell: (hit) => formatCount(hit.likes) },
						{
							key: "updated",
							header: t(`${translationPrefix}.columns.updated`),
							cell: (hit) => formatTimestamp(hit.lastModified),
						},
						{ key: "license", header: t(`${translationPrefix}.columns.license`), cell: (hit) => hit.license ?? "—" },
					]}
					actionsHeader={t(`${translationPrefix}.columns.action`)}
					actions={(hit) => (
						<Button size="xs" variant="light" onClick={() => check(hit.repoId)}>
							{t(`${translationPrefix}.check`)}
						</Button>
					)}
				/>
			)}
		</Stack>
	);
}
