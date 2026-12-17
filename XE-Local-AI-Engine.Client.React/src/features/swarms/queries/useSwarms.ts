import { useMutation, useQueries, useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";

import { getSwarmFact, getSwarmMemory, getSwarmPart, getSwarmRound, listSwarmEvents } from "@/core/api/generated";
import {
	createSwarmMutation,
	deleteSwarmTemplateMutation,
	getSwarmArtifactOptions,
	getSwarmFactQueryKey,
	getSwarmMemoryQueryKey,
	getSwarmOptions,
	getSwarmPartQueryKey,
	getSwarmRoundQueryKey,
	listKnowledgeCollectionsOptions,
	listKnowledgeDocumentsOptions,
	listSwarmEventsQueryKey,
	listSwarmsOptions,
	listSwarmTemplatesOptions,
	saveSwarmTemplateMutation,
	sendSwarmCommandMutation,
	uploadSwarmSourceMutation,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { operationInvalidationKey } from "@/core/api/QueryKeys";
import type { SwarmState } from "@/features/swarms/models/SwarmModels";

export function useSwarmList(offset: number) {
	// This page has no workspace subscription. Refresh it for changes from other operator tabs.
	return useQuery({ ...listSwarmsOptions({ query: { offset } }), gcTime: 0, refetchInterval: 30_000 });
}

export function useSwarmTemplates(offset: number) {
	const client = useQueryClient();
	const invalidate = () => client.invalidateQueries({ queryKey: operationInvalidationKey("listSwarmTemplates") });
	const list = useQuery({ ...listSwarmTemplatesOptions({ query: { offset } }), gcTime: 0 });
	const save = useMutation({ ...saveSwarmTemplateMutation(), gcTime: 0, onSettled: invalidate });
	const remove = useMutation({ ...deleteSwarmTemplateMutation(), gcTime: 0, onSettled: invalidate });
	return { list, save, remove };
}

export function useCreateSwarm() {
	const client = useQueryClient();
	return useMutation({
		...createSwarmMutation(),
		gcTime: 0,
		onSuccess: () => client.invalidateQueries({ queryKey: operationInvalidationKey("listSwarms") }),
	});
}

export function useSwarm(workspaceId: string, connected: boolean, version: number) {
	const query = useQuery({
		...getSwarmOptions({ path: { workspaceId } }),
		gcTime: 0,
		// Degraded hub fallback, with a slow reconciliation floor for a dropped final notification.
		refetchInterval: (entry) => (entry.state.status === "error" ? false : connected ? 60_000 : 3_000),
	});
	const { refetch, isFetching, isError } = query;
	const current = query.data?.version;
	const requested = useRef(0);
	useEffect(() => {
		// A notification can race the initial GET. Recheck after the in-flight response lands.
		if (!isError && !isFetching && current !== undefined && current < version && requested.current < version) {
			requested.current = version;
			refetch().catch(() => undefined);
		}
	}, [current, version, isFetching, isError, refetch]);
	return query;
}

export function useSwarmCommand(workspaceId: string) {
	const client = useQueryClient();
	return useMutation({
		...sendSwarmCommandMutation(),
		gcTime: 0,
		onSettled: async (_receipt, _error, input) => {
			if (input.body.command.action === "Release") {
				await Promise.all(
					["getWorkSession", "listWorkSessionArtifacts", "listWorkSessions"].map((id) =>
						client.invalidateQueries({ queryKey: operationInvalidationKey(id) }),
					),
				);
			}
			await client.invalidateQueries({ queryKey: getSwarmOptions({ path: { workspaceId } }).queryKey });
		},
	});
}

export function useSwarmArtifact(workspaceId: string, revisionId: string) {
	return useQuery({ ...getSwarmArtifactOptions({ path: { workspaceId, revisionId } }), enabled: Boolean(revisionId), gcTime: 0 });
}

export function useSwarmApprovalInputs(workspaceId: string, revisions: string[]) {
	return useQueries({
		queries: revisions.map((revisionId) => ({
			...getSwarmArtifactOptions({ path: { workspaceId, revisionId } }),
			gcTime: 0,
		})),
	});
}

export function useSwarmEvents(workspaceId: string, version: number) {
	const [cursor, setCursor] = useState<number>();
	const through = Math.min(version, cursor ?? version);
	const after = Math.max(0, through - 64);
	const options = { path: { workspaceId }, query: { after } };
	const page = useQuery({
		queryKey: [...listSwarmEventsQueryKey(options), through],
		queryFn: async ({ signal }) => {
			const result = await listSwarmEvents({ ...options, signal, throwOnError: true });
			return result.data.events.filter((entry) => entry.sequence <= through).reverse();
		},
		staleTime: Number.POSITIVE_INFINITY,
		gcTime: 0,
	});
	return {
		events: page.data ?? [],
		error: page.error,
		isPending: page.isPending,
		older: after > 0 ? () => setCursor(after) : undefined,
		newer: through < version ? () => setCursor(through + 64 >= version ? undefined : through + 64) : undefined,
	};
}

export function useSwarmCollections(enabled: boolean, collectionId: string | null, offset: number) {
	const collections = useQuery({ ...listKnowledgeCollectionsOptions(), enabled, gcTime: 0 });
	const documents = useQuery({
		...listKnowledgeDocumentsOptions({ query: { collectionId, offset, limit: 25 } }),
		enabled: enabled && Boolean(collectionId),
		gcTime: 0,
	});
	return { collections, documents };
}

export function useUploadSwarmSource(workspaceId: string) {
	const client = useQueryClient();
	const [file, setFile] = useState<File | null>(null);
	const mutation = useMutation({
		...uploadSwarmSourceMutation(),
		gcTime: 0,
		retry: false,
		onSettled: () => client.invalidateQueries({ queryKey: getSwarmOptions({ path: { workspaceId } }).queryKey }),
	});
	return { file, setFile, mutation };
}

// Knowledge pins and child lifetimes can expire on a read without a new workspace version.
function readAccess(state: SwarmState) {
	return {
		stale: state.session?.sources?.filter((item) => item.stale).map((item) => item.generation),
		retired: state.participants.filter((item) => item.retired).map((item) => item.id),
	};
}

export function useSwarmFact(
	workspaceId: string,
	state: SwarmState,
	factId: string | undefined,
	version: string,
	sequence: number,
) {
	const options = { path: { workspaceId, factId: factId ?? "", version } };
	return useQuery({
		queryKey: [...getSwarmFactQueryKey(options), sequence, readAccess(state)],
		queryFn: async ({ signal }) => (await getSwarmFact({ ...options, signal, throwOnError: true })).data,
		enabled: Boolean(factId),
		gcTime: 0,
		retry: false,
	});
}

export function useSwarmPart(workspaceId: string, sourceId: string, index: number, version: number, enabled: boolean) {
	const options = { path: { workspaceId, sourceId, index } };
	return useQuery({
		queryKey: [...getSwarmPartQueryKey(options), version, enabled],
		queryFn: async ({ signal }) => (await getSwarmPart({ ...options, signal, throwOnError: true })).data,
		enabled,
		gcTime: 0,
		retry: false,
	});
}

export function useSwarmMemory(
	workspaceId: string,
	state: SwarmState,
	participantId: string | undefined,
	version: number,
	enabled: boolean,
) {
	const options = { path: { workspaceId, participantId: participantId ?? "" } };
	return useQuery({
		queryKey: [...getSwarmMemoryQueryKey(options), version, readAccess(state)],
		queryFn: async ({ signal }) => (await getSwarmMemory({ ...options, signal, throwOnError: true })).data,
		enabled: enabled && Boolean(participantId),
		gcTime: 0,
		retry: false,
	});
}

export function useSwarmRound(workspaceId: string, state: SwarmState, ordinal: bigint, version: number) {
	const options = { path: { workspaceId, ordinal: ordinal.toString() } };
	return useQuery({
		queryKey: [...getSwarmRoundQueryKey(options), version, readAccess(state)],
		queryFn: async ({ signal }) => (await getSwarmRound({ ...options, signal, throwOnError: true })).data,
		enabled: ordinal > 0n,
		gcTime: 0,
	});
}
