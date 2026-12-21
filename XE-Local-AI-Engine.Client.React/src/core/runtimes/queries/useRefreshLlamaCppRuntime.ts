import { useQueryClient } from "@tanstack/react-query";

import { getLlamaCppRuntimeOptions, listRuntimeVersionsQueryKey } from "@/core/api/generated/@tanstack/react-query.gen";

// Manual recheck of the llama.cpp runtime status. The mount query (`useLlamaCppRuntimeStatus`) intentionally omits
// `refresh` so the page load stays cheap; this hook fetches the `?refresh=true` variant (which re-resolves recommended
// + upstream-latest against the GitHub release API, behind the backend's 60s rate-limit guard) and writes the fresh
// result into the mount query's cache so every subscriber reflects it without a second mount-key network read.
export function useRefreshLlamaCppRuntime() {
	const queryClient = useQueryClient();

	return async (): Promise<void> => {
		const refreshOptions = getLlamaCppRuntimeOptions({ query: { refresh: true } });
		const fresh = await queryClient.fetchQuery({ ...refreshOptions, networkMode: "always" });
		// Seed the mount-key cache (no `query`) so the panel + banner — which subscribe to the cheap mount read — update
		// in place. The mount query key is the no-param variant; the refresh fetch lives under a distinct key.
		queryClient.setQueryData(getLlamaCppRuntimeOptions().queryKey, fresh);
		await queryClient.invalidateQueries({ queryKey: listRuntimeVersionsQueryKey({ path: { runtimeId: "llamacpp" } }) });
	};
}
