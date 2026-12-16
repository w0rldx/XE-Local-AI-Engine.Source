import { useQuery } from "@tanstack/react-query";

import {
	getWorkSessionCapabilityOptions,
	getWorkSessionOptions,
	listWorkSessionArtifactsOptions,
	listWorkSessionsOptions,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { type FeedOptions, feedQuerySettings } from "@/core/api/QueryKeys";

/**
 * Whether this node serves work sessions at all — the ONE route that still answers when the feature is off, every
 * other one being 404ed by request-path middleware with a bodyless response the client cannot tell from a broken
 * route. The list query is gated on its answer, so a disabled node fires no doomed request. Same shape as
 * `useDevelopmentCapability`, which is the pattern this follows.
 */
export function useWorkSessionCapability() {
	return useQuery({
		...getWorkSessionCapabilityOptions(),
		staleTime: 30_000,
	});
}

export function useWorkSessionList(options: FeedOptions = {}) {
	return useQuery({
		...listWorkSessionsOptions(),
		enabled: options.enabled ?? true,
		refetchInterval: options.pollIntervalMs ?? false,
	});
}

export function useWorkSession(sessionId: string | undefined, options: FeedOptions = {}) {
	return useQuery({
		...getWorkSessionOptions({ path: { sessionId: sessionId ?? "" } }),
		...feedQuerySettings(sessionId, options),
	});
}

export function useWorkSessionArtifacts(sessionId: string | undefined, options: FeedOptions = {}) {
	return useQuery({
		...listWorkSessionArtifactsOptions({ path: { sessionId: sessionId ?? "" }, query: { sinceSeq: 0 } }),
		...feedQuerySettings(sessionId, options),
	});
}
