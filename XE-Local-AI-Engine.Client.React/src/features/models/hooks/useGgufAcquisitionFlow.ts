import { useDisclosure } from "@mantine/hooks";
import { useMemo } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import {
	useActiveGgufAcquisitions,
	useCancelGgufImport,
	useGgufImportCapability,
} from "@/core/model-downloads/queries/useGgufAcquisitions";
import { useActiveGgufDownloads, useCancelGgufDownload } from "@/core/model-downloads/queries/useGgufDownload";
import { useGgufBrowseStore } from "@/core/model-downloads/stores/GgufBrowseStore";
import { toast } from "@/core/ui/notifications/Toast";

/* eslint-disable react-doctor/no-event-handler -- A cancel updates the in-flight set and notifies in its own result callback. */

/**
 * GGUF download progress and cancel, and local import: the GGUF half of the model management page's acquisition (the
 * search and add over every runtime is useRuntimeAcquisition).
 *
 * The in-flight download set lives in a shared store so a download handed off from the advisor's recommendation row
 * becomes visible + cancellable here. useActiveGgufDownloads reconciles the store from the acquisitions hub so
 * downloads survive navigation/refresh — the backend list is the authoritative source of truth.
 */
export function useGgufAcquisitionFlow() {
	const { t } = useTranslation();
	const inFlightDownloads = useGgufBrowseStore((state) => state.inFlightDownloads);
	const removeInFlight = useGgufBrowseStore((state) => state.actions.removeInFlight);
	// Polls GET /downloads every second while any download is Running. Reconciles the store so entries started before
	// a page refresh rehydrate, and terminal entries (Completed/Cancelled/Failed) are removed from the store.
	const downloadStatuses = useActiveGgufDownloads();
	const acquisitionStatuses = useActiveGgufAcquisitions();
	const importStatuses = useMemo(
		() => [...acquisitionStatuses.values()].filter((status) => status.operationKind === "Import"),
		[acquisitionStatuses],
	);
	const importCapability = useGgufImportCapability();
	const cancelGgufImportMutation = useCancelGgufImport();
	const [importModalOpened, { open: openImportModal, close: closeImportModal }] = useDisclosure(false);
	const cancelGgufDownloadMutation = useCancelGgufDownload();

	const handleCancelDownload = (modelName: string): void => {
		cancelGgufDownloadMutation.mutate(modelName, {
			onSuccess: () => {
				removeInFlight(modelName);
				toast.success(t("pages.models.gguf.download.cancelled", "Download cancelled."));
			},
			onError: (error) =>
				toast.error(apiErrorMessage(error, t("pages.models.gguf.download.cancelError", "Could not cancel the download."))),
		});
	};

	const handleCancelImport = (operationId: string): void => {
		cancelGgufImportMutation.mutate(operationId, {
			onError: () => toast.error(t("pages.models.gguf.import.cancelError", "Could not cancel the import.")),
		});
	};

	return {
		inFlightDownloads,
		downloadStatuses,
		handleCancelDownload,
		cancellingModelName: cancelGgufDownloadMutation.isPending ? (cancelGgufDownloadMutation.variables ?? null) : null,
		importCapability,
		importStatuses,
		importModalOpened,
		openImportModal,
		closeImportModal,
		handleCancelImport,
		cancellingOperationId: cancelGgufImportMutation.isPending ? (cancelGgufImportMutation.variables ?? null) : null,
	};
}
