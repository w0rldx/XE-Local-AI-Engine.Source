import { useQuery, useQueryClient } from "@tanstack/react-query";

import type {
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeListResponse as RuntimeList,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeModelListResponse as RuntimeModelList,
} from "@/core/api/generated";
import {
	listLocalModelsQueryKey,
	listRuntimeModelsOptions,
	listRuntimeModelsQueryKey,
	listRuntimeVersionsQueryKey,
	listRuntimesOptions,
} from "@/core/api/generated/@tanstack/react-query.gen";

// No hub pushes runtime setup or server state, so the listing polls while mounted (a chat turn starts a managed server
// and its idle timer stops it behind the page's back), and faster while an install, removal, start or stop runs.
const activeRuntimesPollIntervalMs = 5_000;
const idleRuntimesPollIntervalMs = 10_000;
const activeServerPhases = new Set([
	"Starting",
	"Draining",
	"Preparing",
	"Tokenizer",
	"Splitting",
	"Packing",
	"Profiling",
	"Verifying",
]);

function runtimesPollInterval(list: RuntimeList | undefined): number {
	const active = list?.runtimes.some(({ setup }) =>
		setup
			? setup.install.isRunning ||
				setup.state === "Installing" ||
				setup.state === "Removing" ||
				activeServerPhases.has(setup.server?.phase ?? "")
			: false,
	);
	return active ? activeRuntimesPollIntervalMs : idleRuntimesPollIntervalMs;
}

/** The node's inference runtimes with their setup state. The read never installs or starts anything. */
export function useRuntimes() {
	const queryClient = useQueryClient();
	const options = listRuntimesOptions();
	return useQuery({
		...options,
		networkMode: "always",
		queryFn: async (context) => {
			const previous = queryClient.getQueryData<RuntimeList>(options.queryKey);
			const next = await options.queryFn!(context);
			// An install can finish after the Versions dialog closes. Recheck offers even for same-version repairs.
			for (const runtime of next.runtimes) {
				const prior = previous?.runtimes.find((row) => row.runtimeId === runtime.runtimeId)?.setup;
				if (
					prior &&
					!runtime.setup?.install.isRunning &&
					(prior.install.isRunning ||
						prior.installedVersion !== runtime.setup?.installedVersion ||
						prior.state !== runtime.setup?.state)
				) {
					queryClient
						.invalidateQueries({ queryKey: listRuntimeVersionsQueryKey({ path: { runtimeId: runtime.runtimeId } }) })
						.catch(() => undefined);
					queryClient.invalidateQueries({ queryKey: listRuntimeModelsQueryKey() }).catch(() => undefined);
					queryClient.invalidateQueries({ queryKey: listLocalModelsQueryKey() }).catch(() => undefined);
				}
			}
			return next;
		},
		refetchInterval: (query) => runtimesPollInterval(query.state.data),
	});
}

const activeModelsPollIntervalMs = 5_000;

// No hub pushes Strata preparation, vLLM downloads or verification (llama downloads have one, but the row state is read here), so the
// list polls while a row is mid-flight and stops once every row settled.
function modelsPollInterval(data: RuntimeModelList | undefined): number | false {
	const active = data?.models.some(
		(model) => model.state === "Downloading" || model.state === "Deleting" || model.verification?.running === true,
	);
	return active ? activeModelsPollIntervalMs : false;
}

// What decides whether `GET models` offers a model: its state and its verification. A change in either moves the model
// into or out of that list.
function offerSignature(data: RuntimeModelList): string {
	return data.models
		.map((model) => `${model.routingModelId}|${model.state}|${model.verification?.verified === true}`)
		.sort()
		.join("\n");
}

/**
 * Every runtime's models on this node, whatever their state, with verification and capabilities. When a read finds a
 * model's state or verification changed (a download or verification settled while the list polled), the model list is
 * refetched too, so Set default, the kind and the chat picker follow without a manual refresh.
 */
export function useRuntimeModels() {
	const queryClient = useQueryClient();
	const options = listRuntimeModelsOptions();
	return useQuery({
		...options,
		queryFn: async (context) => {
			const previous = queryClient.getQueryData<RuntimeModelList>(options.queryKey);
			const next = await options.queryFn!(context);
			if (previous !== undefined && offerSignature(previous) !== offerSignature(next)) {
				queryClient.invalidateQueries({ queryKey: listLocalModelsQueryKey() }).catch(() => undefined);
			}
			return next;
		},
		refetchInterval: (query) => modelsPollInterval(query.state.data),
	});
}
