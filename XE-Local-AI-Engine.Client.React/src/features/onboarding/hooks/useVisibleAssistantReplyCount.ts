import { notifyManager, type QueryClient } from "@tanstack/react-query";
import { useCallback, useSyncExternalStore } from "react";

import { countVisibleAssistantReplies } from "@/features/onboarding/data/TourAdvanceSignals";

/**
 * Number of assistant replies currently visible in the query cache, live. Only subscribes while `active`, so a tour
 * step that does not watch for a reply costs nothing.
 */
export function useVisibleAssistantReplyCount(queryClient: QueryClient, active: boolean): number {
	const subscribe = useCallback(
		(onStoreChange: () => void) => {
			if (!active) {
				return () => undefined;
			}
			// The cache notifies synchronously when another component's useQuery builds a query during ITS render, so the
			// update is deferred to the batch flush, as TanStack's own hooks do; otherwise React warns about updating this
			// component while rendering a different one.
			return queryClient.getQueryCache().subscribe(notifyManager.batchCalls(onStoreChange));
		},
		[active, queryClient],
	);
	const getSnapshot = useCallback(() => (active ? countVisibleAssistantReplies(queryClient) : 0), [active, queryClient]);

	return useSyncExternalStore(subscribe, getSnapshot);
}
