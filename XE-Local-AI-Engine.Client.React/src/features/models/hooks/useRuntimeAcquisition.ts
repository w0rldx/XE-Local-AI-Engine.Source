import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type { XeLocalAiEngineClientEndpointsRuntimesV1AddRuntimeModelRequest as AddRuntimeModelRequest } from "@/core/api/generated";
import {
	addRuntimeModelMutation,
	inspectRuntimeArtifactMutation,
	listLocalModelsQueryKey,
	listRuntimeModelsQueryKey,
	searchRuntimesOptions,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { useGgufBrowseStore } from "@/core/model-downloads/stores/GgufBrowseStore";
import { toast } from "@/core/ui/notifications/Toast";

/* eslint-disable react-doctor/no-event-handler, react-doctor/no-chain-state-updates -- An add closes the inspect step, notifies and refreshes both model lists in its own result callback. */

interface InspectTarget {
	readonly runtimeId: string;
	readonly repo: string;
	readonly preferredLabel: string | undefined;
}

/**
 * Search, inspect and add over every runtime. The committed term lives in the shared browse store so it survives a
 * remount; a blank term lists the catalog and each runtime's trending repos. The inspect step is a mutation the
 * operator triggers (it reads the Hub at the repo's current commit), and the confirmed add starts the download.
 */
export function useRuntimeAcquisition() {
	const { t } = useTranslation();
	const queryClient = useQueryClient();
	const query = useGgufBrowseStore((state) => state.browseQuery);
	const setQuery = useGgufBrowseStore((state) => state.actions.setBrowseQuery);
	const search = useQuery(searchRuntimesOptions({ query: { q: query } }));
	const inspect = useMutation(inspectRuntimeArtifactMutation());
	const [target, setTarget] = useState<InspectTarget | null>(null);

	const add = useMutation({
		...addRuntimeModelMutation(),
		onSuccess: async (response, variables) => {
			toast.success(
				response.message?.trim() ||
					(variables.body.sourceArtifactKey ? t("pages.models.strata.started") : t("pages.models.runtimes.added")),
			);
			setTarget(null);
			inspect.reset();
			await Promise.all([
				queryClient.invalidateQueries({ queryKey: listRuntimeModelsQueryKey() }),
				queryClient.invalidateQueries({ queryKey: listLocalModelsQueryKey() }),
			]);
		},
		onError: (error) => toast.error(apiErrorMessage(error, t("pages.models.runtimes.addError"))),
	});

	const openInspect = (runtimeId: string, repo: string, preferredLabel?: string): void => {
		setTarget({ runtimeId, repo, preferredLabel });
		inspect.mutate({ body: { runtimeId, repo } });
	};

	const closeInspect = (): void => {
		setTarget(null);
		inspect.reset();
	};

	return {
		query,
		setQuery,
		search,
		target,
		inspection: inspect.data,
		inspectError: inspect.error,
		openInspect,
		closeInspect,
		confirmAdd: (request: AddRuntimeModelRequest) => add.mutate({ body: request }),
		addCurated: (runtimeId: string, catalogModelId: string) => add.mutate({ body: { runtimeId, catalogModelId } }),
		isAdding: add.isPending,
		addingCatalogId: add.isPending ? (add.variables?.body.catalogModelId ?? null) : null,
	};
}
