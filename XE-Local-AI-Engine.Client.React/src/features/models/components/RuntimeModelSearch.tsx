import {
	Anchor,
	Badge,
	Button,
	Card,
	CloseButton,
	Group,
	Loader,
	SimpleGrid,
	Stack,
	Text,
	TextInput,
	Title,
	Tooltip,
} from "@mantine/core";
import { IconExternalLink, IconPlus, IconSearch } from "@tabler/icons-react";
import { type FormEvent, useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type {
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeCatalogModelResponse as CatalogModel,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeSearchHitResponse as SearchHit,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeSearchResponse as RuntimeSearch,
} from "@/core/api/generated";
import { formatBytes } from "@/core/formatting/BytesFormatting";
import { formatCount } from "@/core/formatting/NumberFormatting";
import { formatTimestamp } from "@/core/formatting/TimeFormatting";
import { LLAMACPP_RUNTIME_ID, VLLM_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import { type RuntimeAvailability, runtimeAvailability } from "@/core/runtimes/models/RuntimeAvailability";
import { ButtonLink } from "@/core/ui/components/ButtonLink/ButtonLink";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { ResponsiveTable, type ResponsiveTableColumn } from "@/core/ui/components/ResponsiveTable/ResponsiveTable";
import { RuntimeFitBadge } from "@/features/models/components/RuntimeFitBadge";

interface RuntimeModelSearchProps {
	readonly runtimes: readonly Runtime[];
	// Simple mode lists only ready runtimes, one line for each that needs setting up, and nothing for an unsupported one.
	readonly simple: boolean;
	readonly result: RuntimeSearch | undefined;
	readonly isSearching: boolean;
	readonly error: unknown;
	readonly query: string;
	readonly onSearch: (query: string) => void;
	// The state of each model this node already has, by routing id: a downloaded one says Installed, any other hides Add.
	readonly installedStates: ReadonlyMap<string, string>;
	// The tested GGUF's fit on this machine, by catalog model id.
	readonly testedFit: ReadonlyMap<string, string>;
	readonly addingCatalogId: string | null;
	readonly onInspect: (runtimeId: string, repo: string, preferredLabel?: string) => void;
	readonly onAddCurated: (runtimeId: string, catalogModelId: string) => void;
}

// A repo id wraps after the owner's slash, never mid-token.
const repoIdStyle = { overflowWrap: "break-word" } as const;

function RepoLink({ repo }: { readonly repo: string }) {
	return (
		<Anchor
			href={`https://huggingface.co/${repo}`}
			target="_blank"
			rel="noopener noreferrer"
			size="sm"
			fw={500}
			style={repoIdStyle}
		>
			{repo}
			<IconExternalLink size={12} style={{ marginLeft: 4, verticalAlign: "middle" }} />
		</Anchor>
	);
}

const compatibilityColors: Readonly<Record<string, string>> = {
	Servable: "green",
	InspectionRequired: "blue",
	NotServable: "red",
};

/**
 * One search box over every runtime: a section per runtime with its state line and its hits, then the catalog's models
 * with a tested-configuration row per runtime. Adding a hit opens the runtime's inspect step; a catalog row of a curated
 * runtime adds directly.
 */
export function RuntimeModelSearch({
	runtimes,
	simple,
	result,
	isSearching,
	error,
	query,
	onSearch,
	installedStates,
	testedFit,
	addingCatalogId,
	onInspect,
	onAddCurated,
}: RuntimeModelSearchProps) {
	const { t } = useTranslation();
	const [input, setInput] = useState(query);
	const availability = new Map(runtimes.map((runtime) => [runtime.runtimeId, runtimeAvailability(runtime)]));
	const listed = runtimes.filter((runtime) => {
		const state = availability.get(runtime.runtimeId);
		return simple ? state === "ready" : true;
	});
	const needsSetup = simple ? runtimes.filter((runtime) => availability.get(runtime.runtimeId) === "setup") : [];
	// A catalog row is offered for a runtime this page lists a section for, and never for an unsupported one.
	const offersRows = (runtimeId: string): boolean =>
		listed.some((runtime) => runtime.runtimeId === runtimeId) && availability.get(runtimeId) !== "unsupported";
	const runtimeName = (runtimeId: string): string =>
		runtimes.find((runtime) => runtime.runtimeId === runtimeId)?.displayName ?? runtimeId;

	const onSubmit = (event: FormEvent): void => {
		event.preventDefault();
		onSearch(input.trim());
	};

	const hitColumns: readonly ResponsiveTableColumn<SearchHit>[] = [
		{
			key: "repo",
			header: t("pages.models.runtimes.columns.repo"),
			primary: true,
			cell: (hit) => (
				<Group gap="xs">
					<RepoLink repo={hit.repo} />
					{hit.isGated ? (
						<Badge color="yellow" variant="light" size="sm">
							{t("pages.models.runtimes.gated")}
						</Badge>
					) : null}
					{hit.isTrustedPublisher ? null : (
						<Badge color="orange" variant="light" size="sm">
							{t("pages.models.runtimes.untrustedPublisher")}
						</Badge>
					)}
					<Tooltip
						label={hit.compatibilityReasons.join(" ")}
						disabled={hit.compatibilityReasons.length === 0}
						multiline={true}
						maw={260}
					>
						<Badge color={compatibilityColors[hit.compatibility] ?? "gray"} variant="outline" size="sm">
							{t(`pages.models.runtimes.compatibility.${hit.compatibility}`, { defaultValue: hit.compatibility })}
						</Badge>
					</Tooltip>
				</Group>
			),
		},
		{ key: "downloads", header: t("pages.models.runtimes.columns.downloads"), cell: (hit) => formatCount(hit.downloads) },
		{ key: "likes", header: t("pages.models.runtimes.columns.likes"), cell: (hit) => formatCount(hit.likes) },
		{
			key: "updated",
			header: t("pages.models.runtimes.columns.updated"),
			cell: (hit) => formatTimestamp(Date.parse(hit.lastModified)),
		},
		{ key: "license", header: t("pages.models.runtimes.columns.license"), cell: (hit) => hit.license ?? "—" },
	];

	const stateLine = (runtime: Runtime, state: RuntimeAvailability | undefined) => {
		if (state === "ready") {
			return (
				<Badge color="green" variant="light">
					{t("pages.models.runtimes.state.ready")}
				</Badge>
			);
		}
		if (state === "unsupported") {
			return (
				<Text size="sm" c="dimmed">
					{t("pages.models.runtimes.state.unsupported", { reason: runtime.setup?.reason ?? "—" })}
				</Text>
			);
		}
		return (
			<Group gap="xs">
				<Badge color="gray" variant="light">
					{t("pages.models.runtimes.state.notSetUp")}
				</Badge>
				<SetupLink />
			</Group>
		);
	};

	return (
		<Card withBorder={true} radius="md" p="lg" data-testid="runtime-model-search">
			<Stack gap="md">
				<Group gap="xs" align="center">
					<IconSearch size={20} />
					<Title order={2} size="h4">
						{t("pages.models.runtimes.title")}
					</Title>
				</Group>
				<form onSubmit={onSubmit}>
					<Group gap="sm" align="flex-end">
						<TextInput
							style={{ flex: 1 }}
							label={t("pages.models.runtimes.searchLabel")}
							placeholder={t("pages.models.runtimes.searchPlaceholder")}
							value={input}
							onChange={(event) => setInput(event.currentTarget.value)}
							rightSection={
								input.length > 0 || query.length > 0 ? (
									<CloseButton
										size="sm"
										aria-label={t("pages.models.runtimes.clearSearch")}
										onClick={() => {
											setInput("");
											onSearch("");
										}}
									/>
								) : null
							}
						/>
						<Button type="submit" leftSection={<IconSearch size={16} />} loading={isSearching}>
							{t("pages.models.runtimes.search")}
						</Button>
					</Group>
				</form>

				{error ? <InlineErrorAlert message={apiErrorMessage(error, t("pages.models.runtimes.searchError"))} /> : null}

				{needsSetup.map((runtime) => (
					<Group key={runtime.runtimeId} gap="xs" data-testid={`runtime-setup-line-${runtime.runtimeId}`}>
						<Text size="sm">{t("pages.models.runtimes.setupLine", { runtime: runtime.displayName })}</Text>
						<SetupLink />
					</Group>
				))}

				{listed.map((runtime) => {
					const state = availability.get(runtime.runtimeId);
					const section = result?.sections.find((candidate) => candidate.runtimeId === runtime.runtimeId);
					return (
						<Stack key={runtime.runtimeId} gap="xs" data-testid={`runtime-section-${runtime.runtimeId}`}>
							<Group gap="sm">
								<Title order={3} size="h5">
									{runtime.displayName}
								</Title>
								{stateLine(runtime, state)}
							</Group>
							{section?.searchError ? <InlineErrorAlert message={section.searchError} /> : null}
							{isSearching && section === undefined ? <Loader size="sm" /> : null}
							{state !== "unsupported" && section && section.hits.length === 0 && !section.searchError ? (
								<Text size="sm" c="dimmed">
									{t("pages.models.runtimes.noHits")}
								</Text>
							) : null}
							{state !== "unsupported" && section && section.hits.length > 0 ? (
								<ResponsiveTable
									rows={section.hits}
									columns={hitColumns}
									rowKey={(hit) => hit.repo}
									minWidth={760}
									actionsHeader={t("pages.models.runtimes.columns.action")}
									actions={(hit) => (
										<Button
											size="xs"
											variant="light"
											leftSection={<IconPlus size={14} />}
											disabled={hit.compatibility === "NotServable"}
											onClick={() => onInspect(runtime.runtimeId, hit.repo)}
											aria-label={t("pages.models.runtimes.addAria", { repo: hit.repo, runtime: runtime.displayName })}
										>
											{t("pages.models.runtimes.add")}
										</Button>
									)}
								/>
							) : null}
						</Stack>
					);
				})}

				{(result?.catalog ?? []).length > 0 ? (
					<Stack gap="xs">
						<Title order={3} size="h5">
							{t("pages.models.runtimes.catalog.title")}
						</Title>
						<Text size="sm" c="dimmed">
							{t("pages.models.runtimes.catalog.hint")}
						</Text>
						<SimpleGrid cols={{ base: 1, md: 2 }}>
							{(result?.catalog ?? []).map((card) => (
								<CatalogCard
									key={card.catalogModelId ?? card.displayName}
									card={card}
									offersRows={offersRows}
									runtimeName={runtimeName}
									installedStates={installedStates}
									testedFit={testedFit}
									addingCatalogId={addingCatalogId}
									onInspect={onInspect}
									onAddCurated={onAddCurated}
								/>
							))}
						</SimpleGrid>
					</Stack>
				) : null}
			</Stack>
		</Card>
	);
}

function SetupLink() {
	const { t } = useTranslation();
	return (
		<ButtonLink to="/node-settings" search={{ section: "runtimes" }} variant="subtle" size="xs">
			{t("pages.models.runtimes.setUpInSettings")}
		</ButtonLink>
	);
}

interface CatalogCardProps {
	readonly card: CatalogModel;
	readonly offersRows: (runtimeId: string) => boolean;
	readonly runtimeName: (runtimeId: string) => string;
	readonly installedStates: ReadonlyMap<string, string>;
	readonly testedFit: ReadonlyMap<string, string>;
	readonly addingCatalogId: string | null;
	readonly onInspect: (runtimeId: string, repo: string, preferredLabel?: string) => void;
	readonly onAddCurated: (runtimeId: string, catalogModelId: string) => void;
}

// One catalog model and its tested configuration per runtime. A GGUF row opens the inspect step on the tested quant; a
// curated vLLM row is added by its catalog id. A card without a row for a listed runtime is not shown.
function CatalogCard({
	card,
	offersRows,
	runtimeName,
	installedStates,
	testedFit,
	addingCatalogId,
	onInspect,
	onAddCurated,
}: CatalogCardProps) {
	const { t } = useTranslation();
	const gguf = card.gguf && offersRows(LLAMACPP_RUNTIME_ID) ? card.gguf : null;
	const vllm = card.vllm && offersRows(VLLM_RUNTIME_ID) ? card.vllm : null;
	if (gguf === null && vllm === null) {
		return null;
	}
	const installed = (routingId: string): boolean => installedStates.get(routingId) === "Downloaded";
	const installedBadge = (
		<Badge color="teal" variant="light" size="sm">
			{t("pages.models.runtimes.catalog.installed")}
		</Badge>
	);
	const testedBadge = (
		<Badge color="teal" variant="outline" size="sm">
			{t("pages.models.runtimes.testedConfiguration")}
		</Badge>
	);
	return (
		<Card withBorder={true} radius="md" p="sm" data-testid={`catalog-card-${card.catalogModelId ?? card.displayName}`}>
			<Stack gap="xs">
				<Text fw={600}>{card.displayName}</Text>
				<Text size="xs" c="dimmed">
					{[card.publisher, card.license].filter(Boolean).join(" · ")}
				</Text>
				{gguf ? (
					<Group gap="xs" justify="space-between" data-testid="catalog-row-gguf">
						<Stack gap={2}>
							<Group gap="xs">
								<Text size="sm">{runtimeName(LLAMACPP_RUNTIME_ID)}</Text>
								{gguf.tested ? testedBadge : null}
								{card.catalogModelId ? <RuntimeFitBadge verdict={testedFit.get(card.catalogModelId)} /> : null}
								{gguf.testedArtifactKey && installed(`rt:${LLAMACPP_RUNTIME_ID}/${gguf.testedArtifactKey}`)
									? installedBadge
									: null}
							</Group>
							<Text size="xs" c="dimmed">
								{[gguf.repo, gguf.testedQuant, gguf.testedSizeBytes ? formatBytes(gguf.testedSizeBytes) : null]
									.filter(Boolean)
									.join(" · ")}
							</Text>
						</Stack>
						<Button
							size="xs"
							variant="light"
							onClick={() => onInspect(LLAMACPP_RUNTIME_ID, gguf.repo, gguf.testedQuant ?? undefined)}
							aria-label={t("pages.models.runtimes.addAria", { repo: gguf.repo, runtime: runtimeName(LLAMACPP_RUNTIME_ID) })}
						>
							{t("pages.models.runtimes.add")}
						</Button>
					</Group>
				) : null}
				{vllm ? (
					<Group gap="xs" justify="space-between" data-testid="catalog-row-vllm">
						<Stack gap={2}>
							<Group gap="xs">
								<Text size="sm">{runtimeName(VLLM_RUNTIME_ID)}</Text>
								{testedBadge}
								{installed(`rt:${VLLM_RUNTIME_ID}/${vllm.artifactKey}`) ? installedBadge : null}
							</Group>
							<Text size="xs" c="dimmed">
								{t("pages.models.runtimes.catalog.vllmFacts", {
									repo: vllm.repo,
									size: formatBytes(vllm.approxDownloadBytes),
									gib: vllm.gpuMemoryGiB,
									capability: vllm.minComputeCapability,
								})}
							</Text>
						</Stack>
						{vllm.catalogModelId && !installedStates.has(`rt:${VLLM_RUNTIME_ID}/${vllm.artifactKey}`) ? (
							<Button
								size="xs"
								variant="light"
								loading={addingCatalogId === vllm.catalogModelId}
								onClick={() => onAddCurated(VLLM_RUNTIME_ID, vllm.catalogModelId ?? "")}
								aria-label={t("pages.models.runtimes.addAria", { repo: vllm.repo, runtime: runtimeName(VLLM_RUNTIME_ID) })}
							>
								{t("pages.models.runtimes.add")}
							</Button>
						) : null}
					</Group>
				) : null}
			</Stack>
		</Card>
	);
}
