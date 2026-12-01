import { useDisclosure } from "@mantine/hooks";
import { useQuery } from "@tanstack/react-query";
import { useCallback, useState } from "react";

import { getLocalModelDetailsOptions } from "@/core/api/generated/@tanstack/react-query.gen";

/**
 * The per-model details dialog. Its details endpoint is fetched only while the dialog is open for a named model the
 * list offers (`readable`), so the page never carries a persistent details read and never asks for the details of a
 * model still downloading or awaiting its verification. `clear` is the delete path: the model it described is gone.
 */
export function useModelDetailsDialog(readable: (modelName: string) => boolean) {
	// The model whose details dialog is open (also the only model whose details endpoint is fetched).
	const [modelName, setModelName] = useState<string | undefined>();
	const [opened, { open: openDialog, close }] = useDisclosure(false);

	const {
		data: details,
		isFetching,
		error,
	} = useQuery({
		...getLocalModelDetailsOptions({ path: { modelName: modelName ?? "" } }),
		enabled: opened && modelName !== undefined && modelName.length > 0 && readable(modelName),
	});

	const open = useCallback(
		(name: string) => {
			setModelName(name);
			openDialog();
		},
		[openDialog],
	);

	const clear = useCallback(() => {
		close();
		setModelName(undefined);
	}, [close]);

	return { modelName, opened, open, close, clear, details, isFetching, error };
}
