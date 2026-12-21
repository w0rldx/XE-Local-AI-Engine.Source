import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";

import {
	getLlamaCppRuntimeQueryKey,
	importRuntimeVersionsMutation,
	listLocalModelsQueryKey,
	listRuntimeModelsQueryKey,
	listRuntimesQueryKey,
	listRuntimeVersionsOptions,
	selectRuntimeVersionMutation,
} from "@/core/api/generated/@tanstack/react-query.gen";

export function useRuntimeVersions(runtimeId: string) {
	const client = useQueryClient();
	const options = listRuntimeVersionsOptions({ path: { runtimeId } });
	const versions = useQuery({
		...options,
		// The loopback node remains reachable without an internet connection.
		networkMode: "always",
		// A second node sharing the cache may switch versions. The inventory has no hub.
		refetchInterval: 10000,
	});
	const refresh = (result: typeof versions.data) => {
		if (result) {
			client.setQueryData(options.queryKey, result);
		}
		// A stalled background refetch must not keep the modal locked after a response.
		Promise.all([
			client.invalidateQueries({ queryKey: options.queryKey }),
			client.invalidateQueries({ queryKey: listRuntimesQueryKey() }),
			client.invalidateQueries({ queryKey: listRuntimeModelsQueryKey() }),
			client.invalidateQueries({ queryKey: listLocalModelsQueryKey() }),
			runtimeId === "llamacpp" && client.invalidateQueries({ queryKey: getLlamaCppRuntimeQueryKey() }),
		]).catch(() => undefined);
	};
	const selection = useMutation({ ...selectRuntimeVersionMutation(), networkMode: "always", onSettled: refresh });
	const catalog = useMutation({ ...importRuntimeVersionsMutation(), gcTime: 0, networkMode: "always", onSettled: refresh });
	return { versions, selection, catalog };
}
