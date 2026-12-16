import { useMutation, useQueries, useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef } from "react";

import { listSwarmEvents } from "@/core/api/generated";
import {
	createSwarmMutation,
	getSwarmArtifactOptions,
	getSwarmOptions,
	listSwarmEventsQueryKey,
	listSwarmsOptions,
	sendSwarmCommandMutation,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { operationInvalidationKey } from "@/core/api/QueryKeys";

export function useSwarmList(offset: number) {
	// This page has no workspace subscription. Refresh it for changes from other operator tabs.
	return useQuery({ ...listSwarmsOptions({ query: { offset } }), gcTime: 0, refetchInterval: 30_000 });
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
	// Sequences are contiguous and immutable. Only the unfinished page needs another GET on a new commit.
	const pageSize = 64;
	const pages = useQueries({
		queries: Array.from({ length: Math.ceil(version / pageSize) }, (_, index) => {
			const after = index * pageSize;
			const through = Math.min(version, after + pageSize);
			const options = { path: { workspaceId }, query: { after } };
			return {
				queryKey: [...listSwarmEventsQueryKey(options), through],
				queryFn: async ({ signal }: { signal: AbortSignal }) => {
					const result = await listSwarmEvents({ ...options, signal, throwOnError: true });
					return result.data.events.filter((entry) => entry.sequence <= through);
				},
				staleTime: Number.POSITIVE_INFINITY,
				gcTime: 0,
			};
		}),
	});
	return {
		events: pages.flatMap((page) => page.data ?? []).reverse(),
		error: pages.find((page) => page.isError)?.error,
		isPending: pages.some((page) => page.isPending),
	};
}
