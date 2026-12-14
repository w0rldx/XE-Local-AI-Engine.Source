import { Badge, Button, Divider, Group, Loader, Text, TextInput } from "@mantine/core";
import { useDisclosure } from "@mantine/hooks";
import { IconDatabase, IconRefresh, IconRefreshAlert } from "@tabler/icons-react";
import { useCallback, useMemo, useState } from "react";
import { useTranslation } from "react-i18next";

import { useDevelopmentRepositories } from "@/core/development/queries/useDevelopmentRepositories";
import { TutorialInvitation } from "@/core/onboarding/components/TutorialInvitation/TutorialInvitation";
import { EmptyState } from "@/core/ui/components/EmptyState/EmptyState";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { PageHeader } from "@/core/ui/components/PageHeader/PageHeader";
import { PageShell } from "@/core/ui/components/PageShell/PageShell";
import { SectionCard } from "@/core/ui/components/SectionCard/SectionCard";
import { useServerPageState, useServerTablePagination } from "@/core/ui/components/TablePagination/useTablePagination";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { toast } from "@/core/ui/notifications/Toast";
import { KnowledgeDocumentDrawer } from "@/features/knowledge/components/KnowledgeDocumentDrawer";
import { KnowledgeDocumentsTable } from "@/features/knowledge/components/KnowledgeDocumentsTable";
import { KnowledgeEmbeddingModelAlert } from "@/features/knowledge/components/KnowledgeEmbeddingModelAlert";
import { KnowledgeRepositoryImportPanel } from "@/features/knowledge/components/KnowledgeRepositoryImportPanel";
import { KnowledgeSearchPanel } from "@/features/knowledge/components/KnowledgeSearchPanel";
import { KnowledgeUploadPanel } from "@/features/knowledge/components/KnowledgeUploadPanel";
import { useKnowledgeBaseHub } from "@/features/knowledge/hooks/useKnowledgeBaseHub";
import {
	KNOWLEDGE_DEFAULT_COLLECTION_ID,
	type KnowledgeDocument,
	normalizeKnowledgeCollectionId,
} from "@/features/knowledge/models/KnowledgeModels";
import { knowledgeErrorMessage } from "@/features/knowledge/queries/KnowledgeErrorMessage";
import {
	useDeleteKnowledgeDocument,
	useKnowledgeCollections,
	useKnowledgeDocumentDetail,
	useKnowledgeDocumentNames,
	useKnowledgeDocumentPage,
	useKnowledgeEmbeddingAvailability,
	useReindexKnowledgeCorpus,
	useReindexKnowledgeDocument,
} from "@/features/knowledge/queries/useKnowledgeDocuments";
import { useKnowledgeRepositoryImport } from "@/features/knowledge/queries/useKnowledgeRepositoryImport";
import { useKnowledgeSearch } from "@/features/knowledge/queries/useKnowledgeSearch";
import { useKnowledgeUpload } from "@/features/knowledge/queries/useKnowledgeUpload";

/* eslint-disable react-doctor/no-event-handler, react-doctor/no-chain-state-updates -- Mutation callbacks must coordinate the drawer selection and server-result notifications after each user action. */

// Knowledge-base management surface: ingest documents (drag-drop upload), watch them move through the
// extract→chunk→embed→index pipeline (live via the SignalR hub), search the indexed corpus, inspect a document's
// chunks, reindex (single or all-stale), and delete. Server state flows through TanStack Query; the hub layers live
// invalidation so indexing transitions refresh the table without a manual reload. Mirrors the Model-management
// page's structure (eyebrow + title + refresh header, bordered section cards).
export function KnowledgeBase() {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const [collectionId, setCollectionId] = useState(KNOWLEDGE_DEFAULT_COLLECTION_ID);
	const [collectionDraft, setCollectionDraft] = useState(KNOWLEDGE_DEFAULT_COLLECTION_ID);
	const normalizedCollectionDraft = normalizeKnowledgeCollectionId(collectionDraft);
	// The collections the node already holds documents in, offered beside the free-text box; the open one is the badge.
	const { data: knownCollections } = useKnowledgeCollections();
	const otherCollections = (knownCollections ?? []).filter((id) => id !== collectionId);

	// Live indexing-status invalidation for the lifetime of this page.
	useKnowledgeBaseHub();

	// The server pages the list; a repository import can hold tens of thousands of documents.
	const pager = useServerPageState("knowledge-documents");
	const {
		data: documentPage,
		isLoading,
		error,
		refetch,
		isFetching,
	} = useKnowledgeDocumentPage(collectionId, pager.pageSize, (pager.page - 1) * pager.pageSize);
	const documentList = useMemo<readonly KnowledgeDocument[]>(() => documentPage?.items ?? [], [documentPage]);
	const totalDocuments = documentPage?.totalCount ?? 0;
	// From the server, over the whole collection: a stale document on another page still offers the reindex.
	const hasStaleDocuments = documentPage?.hasStaleDocuments === true;
	const pagination = useServerTablePagination({ ...pager, totalItems: totalDocuments });

	// Ingestion precondition: the background embedder needs a resolvable embedding model, and without one the server
	// accepts the upload and fails the document minutes later. The verdict comes from the list endpoint because that is
	// the resolver ingestion runs; the installed-model list classifies by NAME and disagrees on a custom-named model.
	// Gated on `isSuccess` so neither the first paint nor a failed call flashes an alert the node may not deserve.
	const embeddingAvailabilityQuery = useKnowledgeEmbeddingAvailability(collectionId);
	const embeddingModelMissing = embeddingAvailabilityQuery.isSuccess && embeddingAvailabilityQuery.data === false;

	const upload = useKnowledgeUpload(collectionId);
	const search = useKnowledgeSearch(collectionId);
	// The hits' documents can sit on any page of the list, so their names are asked for by id.
	const hitDocumentNames = useKnowledgeDocumentNames(search.results.map((hit) => hit.documentId));
	const repositoriesQuery = useDevelopmentRepositories();

	// The document whose detail drawer is open (also the only document whose detail endpoint is fetched).
	const [detailDocumentId, setDetailDocumentId] = useState<string | undefined>();
	const [drawerOpened, { open: openDrawer, close: closeDrawer }] = useDisclosure(false);
	const { data: detail, isFetching: detailIsFetching } = useKnowledgeDocumentDetail(detailDocumentId ?? "", drawerOpened);

	const deleteMutation = useDeleteKnowledgeDocument({
		onSuccess: () => {
			toast.success(t("pages.knowledgeBase.delete.success", "Document removed from the knowledge base."));
			closeDrawer();
			setDetailDocumentId(undefined);
		},
		onError: (mutationError) =>
			toast.error(knowledgeErrorMessage(mutationError, t("pages.knowledgeBase.delete.error", "Failed to delete the document."))),
	});

	const reindexMutation = useReindexKnowledgeDocument({
		onSuccess: () => toast.success(t("pages.knowledgeBase.reindex.success", "Reindexing started.")),
		onError: (mutationError) =>
			toast.error(knowledgeErrorMessage(mutationError, t("pages.knowledgeBase.reindex.error", "Failed to start reindexing."))),
	});

	const reindexCorpusMutation = useReindexKnowledgeCorpus({
		onSuccess: (enqueuedCount) =>
			toast.success(
				t("pages.knowledgeBase.reindexCorpus.success", "Reindexing {{count}} document(s).", { count: enqueuedCount }),
			),
		onError: (mutationError) =>
			toast.error(
				knowledgeErrorMessage(mutationError, t("pages.knowledgeBase.reindexCorpus.error", "Failed to start reindexing.")),
			),
	});

	const repositoryImportMutation = useKnowledgeRepositoryImport({
		onSuccess: (result) => {
			if (result.updatedDocuments > 0 || result.removedDocuments > 0) {
				search.reset(result.collectionId);
			}
			const message = t(
				"pages.knowledgeBase.repository.success",
				"Repository import queued {{count}} document(s): {{added}} added, {{updated}} updated, {{removed}} removed; {{deduplicated}} unchanged document(s) were reused.",
				{
					count: result.enqueuedDocuments,
					added: result.addedDocuments,
					updated: result.updatedDocuments,
					removed: result.removedDocuments,
					deduplicated: result.deduplicatedDocuments,
				},
			);
			if (result.queueCapacityReached) {
				toast.warning(
					`${message} ${t("pages.knowledgeBase.repository.queueFull", "The indexing queue is full; retry to continue.")}`,
				);
			} else {
				toast.success(message);
			}
		},
		onError: (mutationError) =>
			toast.error(
				knowledgeErrorMessage(mutationError, t("pages.knowledgeBase.repository.error", "Failed to import the repository.")),
			),
	});

	const isActionPending =
		deleteMutation.isPending ||
		reindexMutation.isPending ||
		reindexCorpusMutation.isPending ||
		repositoryImportMutation.isPending;

	const openCollection = useCallback(
		(next: string | undefined): void => {
			if (!next || next === collectionId) {
				return;
			}
			setCollectionId(next);
			setCollectionDraft(next);
			pager.onPageChange(1);
			closeDrawer();
			setDetailDocumentId(undefined);
		},
		[closeDrawer, collectionId, pager.onPageChange],
	);

	const openDetail = useCallback(
		(documentId: string): void => {
			setDetailDocumentId(documentId);
			openDrawer();
		},
		[openDrawer],
	);

	const handleReindex = useCallback(
		(documentId: string): void => {
			reindexMutation.mutate({ path: { documentId } });
		},
		[reindexMutation],
	);

	const confirmDelete = useCallback(
		async (document: KnowledgeDocument): Promise<void> => {
			const confirmed = await confirm({
				title: t("pages.knowledgeBase.delete.title", "Delete document"),
				description: t(
					"pages.knowledgeBase.delete.description",
					"Delete '{{name}}' and its indexed chunks from the knowledge base? This cannot be undone.",
					{ name: document.displayName },
				),
				confirmationText: t("common.delete", "Delete"),
				cancellationText: t("common.cancel", "Cancel"),
			});
			if (confirmed) {
				deleteMutation.mutate(
					{ path: { documentId: document.documentId } },
					{ onSuccess: () => search.reset(document.collectionId) },
				);
			}
		},
		[confirm, deleteMutation, search, t],
	);

	const importRepository = useCallback(
		(selectedFolderId: string): void => {
			repositoryImportMutation.mutate({ body: { selectedFolderId, collectionId } });
		},
		[collectionId, repositoryImportMutation],
	);

	return (
		<PageShell>
			{/* The blocking precondition comes first: below the tutorial banner it fell off a phone's first screen. */}
			{embeddingModelMissing ? <KnowledgeEmbeddingModelAlert /> : null}
			<TutorialInvitation tutorialId="knowledge-base-basics" />
			<PageHeader
				icon={<IconDatabase size={24} />}
				title={t("pages.knowledgeBase.title", "Knowledge base")}
				subtitle={t("pages.knowledgeBase.subtitle", "Upload documents, index them, and search grounded knowledge.")}
				data-tour="knowledge-overview"
				actions={
					<>
						{hasStaleDocuments ? (
							<Button
								variant="light"
								color="orange"
								leftSection={<IconRefreshAlert size={16} />}
								onClick={() => reindexCorpusMutation.mutate({})}
								disabled={isActionPending}
								data-testid="knowledge-reindex-stale"
							>
								{t("pages.knowledgeBase.reindexCorpus.action", "Reindex stale")}
							</Button>
						) : null}
						<Button variant="subtle" leftSection={<IconRefresh size={16} />} onClick={() => refetch()} disabled={isFetching}>
							{t("common.refresh", "Refresh")}
						</Button>
					</>
				}
			/>

			{error ? (
				<InlineErrorAlert
					message={knowledgeErrorMessage(error, t("pages.knowledgeBase.loadError", "Could not load the knowledge base."))}
				/>
			) : null}

			<SectionCard>
				<Group align="flex-end" justify="space-between" wrap="wrap">
					<TextInput
						label={t("pages.knowledgeBase.collection.label", "Collection")}
						description={t(
							"pages.knowledgeBase.collection.description",
							"Uploads, repository imports, document lists, and searches stay inside this namespace.",
						)}
						value={collectionDraft}
						onChange={(event) => setCollectionDraft(event.currentTarget.value)}
						error={
							collectionDraft.trim().length > 0 && !normalizedCollectionDraft
								? t("pages.knowledgeBase.collection.invalid", "Use 1–128 letters, digits, dots, underscores, or hyphens.")
								: undefined
						}
						style={{ flex: "1 1 24rem" }}
						data-testid="knowledge-collection-input"
					/>
					<Group gap="sm">
						<Badge variant="light" size="lg" data-testid="knowledge-active-collection">
							{collectionId}
						</Badge>
						<Button
							variant="light"
							onClick={() => openCollection(normalizedCollectionDraft)}
							disabled={!normalizedCollectionDraft || normalizedCollectionDraft === collectionId}
						>
							{t("pages.knowledgeBase.collection.open", "Open collection")}
						</Button>
					</Group>
				</Group>
				{otherCollections.length > 0 ? (
					<Group gap="xs" mt="sm" role="group" aria-label={t("pages.knowledgeBase.collection.known", "Known collections")}>
						<Text size="xs" c="dimmed">
							{t("pages.knowledgeBase.collection.known", "Known collections")}
						</Text>
						{otherCollections.map((id) => (
							<Button key={id} size="compact-xs" variant="default" onClick={() => openCollection(id)}>
								{id}
							</Button>
						))}
					</Group>
				) : null}
			</SectionCard>

			<SectionCard title={t("pages.knowledgeBase.upload.heading", "Add documents")} data-tour="knowledge-upload">
				<KnowledgeUploadPanel
					pendingUploads={upload.pendingUploads}
					disabled={embeddingModelMissing}
					onUpload={upload.uploadFiles}
				/>
				<Divider label={t("pages.knowledgeBase.repository.divider", "Or import a repository")} labelPosition="center" />
				<KnowledgeRepositoryImportPanel
					repositories={repositoriesQuery.data ?? []}
					isLoading={repositoriesQuery.isLoading}
					isImporting={repositoryImportMutation.isPending}
					onImport={importRepository}
				/>
			</SectionCard>

			<SectionCard
				title={t("pages.knowledgeBase.documents.heading", "Documents")}
				icon={<IconDatabase size={22} />}
				data-tour="knowledge-documents"
			>
				{isLoading ? (
					<Group gap="sm">
						<Loader size="sm" />
						<Text c="dimmed">{t("pages.knowledgeBase.documents.loading", "Loading documents…")}</Text>
					</Group>
				) : totalDocuments === 0 ? (
					<EmptyState message={t("pages.knowledgeBase.documents.empty", "No documents yet. Upload one above to get started.")} />
				) : (
					<KnowledgeDocumentsTable
						documents={documentList}
						pagination={pagination}
						isActionPending={isActionPending}
						onOpenDetail={openDetail}
						onReindex={handleReindex}
						onDelete={confirmDelete}
					/>
				)}
			</SectionCard>

			<SectionCard title={t("pages.knowledgeBase.search.heading", "Search")} data-tour="knowledge-search">
				<KnowledgeSearchPanel search={search} documentNames={hitDocumentNames} />
			</SectionCard>

			<KnowledgeDocumentDrawer opened={drawerOpened} detail={detail} isLoading={detailIsFetching} onClose={closeDrawer} />
		</PageShell>
	);
}
