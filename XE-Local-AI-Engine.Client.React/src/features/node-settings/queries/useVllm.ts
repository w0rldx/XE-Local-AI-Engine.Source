import { type UseMutationOptions, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";

import type {
	XeLocalAiEngineClientEndpointsVllmV1VllmCustomModelChangeResponse as VllmCustomModelChange,
	XeLocalAiEngineClientEndpointsVllmV1VllmStatusResponse as VllmStatus,
} from "@/core/api/generated";
import {
	addVllmCustomModelMutation,
	cancelVllmRuntimeInstallMutation,
	deleteVllmModelMutation,
	downloadVllmModelMutation,
	getVllmStatusOptions,
	getVllmStatusQueryKey,
	inspectVllmCustomModelMutation,
	installVllmRuntimeMutation,
	removeVllmRuntimeMutation,
	searchVllmCustomModelsOptions,
	stopVllmServerMutation,
	updateVllmCustomModelMutation,
	verifyVllmModelMutation,
} from "@/core/api/generated/@tanstack/react-query.gen";

// Server state for the managed vLLM card. The status read never installs or starts anything, so it is safe on mount.
// No hub pushes vLLM state, so it polls while the card is mounted (a chat turn starts the server and the idle timer
// stops it behind the page's back), and faster while an install, download, verification, start or stop is in flight.

const vllmActivePollIntervalMs = 5_000;
const vllmIdlePollIntervalMs = 10_000;

/** The poll cadence for a status: fast while anything on the card is mid-flight, slow otherwise. */
function vllmPollIntervalMs(status: VllmStatus | undefined): number {
	if (status === undefined) {
		return vllmIdlePollIntervalMs;
	}
	const active =
		status.isRunning ||
		status.state === "Installing" ||
		status.state === "Removing" ||
		status.server.phase === "Starting" ||
		status.server.phase === "Draining" ||
		status.models.some((model) => model.verifying || model.state === "Downloading" || model.state === "Deleting");
	return active ? vllmActivePollIntervalMs : vllmIdlePollIntervalMs;
}

export function useVllmStatus() {
	return useQuery({
		...getVllmStatusOptions(),
		refetchInterval: (query) => vllmPollIntervalMs(query.state.data),
	});
}

// Every vLLM mutation answers with the fresh status the node computed after the change, so it is written straight
// into the cache; a refetch would only read the same state again.
function useStatusMutation<TError, TVariables>(options: UseMutationOptions<VllmStatus, TError, TVariables>) {
	const queryClient = useQueryClient();
	return useMutation({
		...options,
		onSuccess: (data) => queryClient.setQueryData(getVllmStatusQueryKey(), data),
	});
}

export const useInstallVllmRuntime = () => useStatusMutation(installVllmRuntimeMutation());
export const useCancelVllmRuntimeInstall = () => useStatusMutation(cancelVllmRuntimeInstallMutation());
export const useRemoveVllmRuntime = () => useStatusMutation(removeVllmRuntimeMutation());
export const useDownloadVllmModel = () => useStatusMutation(downloadVllmModelMutation());
export const useVerifyVllmModel = () => useStatusMutation(verifyVllmModelMutation());
export const useDeleteVllmModel = () => useStatusMutation(deleteVllmModelMutation());
export const useStopVllmServer = () => useStatusMutation(stopVllmServerMutation());

/** The most results the node returns for one search; the server clamps to the same number. */
const vllmCustomSearchLimit = 30;

/** Hub search for the add panel; it runs only for a submitted, non-empty query. */
export function useSearchVllmCustomModels(query: string) {
	return useQuery({
		...searchVllmCustomModelsOptions({ query: { q: query, limit: vllmCustomSearchLimit } }),
		enabled: query.length > 0,
	});
}

// The pre-check reads the Hub at the branch's current commit, so it is a mutation the operator triggers, never cached.
export const useInspectVllmCustomModel = () => useMutation(inspectVllmCustomModelMutation());

// Add and edit answer with the fresh status beside the model id, written into the cache like every other vLLM change.
function useCustomModelChange<TError, TVariables>(options: UseMutationOptions<VllmCustomModelChange, TError, TVariables>) {
	const queryClient = useQueryClient();
	return useMutation({
		...options,
		onSuccess: (data) => queryClient.setQueryData(getVllmStatusQueryKey(), data.status),
	});
}

export const useAddVllmCustomModel = () => useCustomModelChange(addVllmCustomModelMutation());
export const useUpdateVllmCustomModel = () => useCustomModelChange(updateVllmCustomModelMutation());
