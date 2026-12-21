import { useMutation, useQueryClient } from "@tanstack/react-query";

import type {
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeListResponse as RuntimeList,
} from "@/core/api/generated";
import {
	listLocalModelsQueryKey,
	listRuntimeModelsQueryKey,
	listRuntimeVersionsQueryKey,
	listRuntimesQueryKey,
	runRuntimeActionMutation,
} from "@/core/api/generated/@tanstack/react-query.gen";

// An action answers with the runtime as the node computed it after the change, so it replaces that runtime in the cache.
// Installing or removing a runtime also changes which of its models the node lists and offers.
export function useRuntimeAction() {
	const queryClient = useQueryClient();
	return useMutation({
		...runRuntimeActionMutation(),
		networkMode: "always",
		onSuccess: (runtime: Runtime) => {
			queryClient.setQueryData<RuntimeList>(listRuntimesQueryKey(), (list) =>
				list ? { ...list, runtimes: list.runtimes.map((item) => (item.runtimeId === runtime.runtimeId ? runtime : item)) } : list,
			);
			queryClient
				.invalidateQueries({ queryKey: listRuntimeVersionsQueryKey({ path: { runtimeId: runtime.runtimeId } }) })
				.catch(() => undefined);
			queryClient.invalidateQueries({ queryKey: listRuntimeModelsQueryKey() }).catch(() => undefined);
			queryClient.invalidateQueries({ queryKey: listLocalModelsQueryKey() }).catch(() => undefined);
		},
	});
}
