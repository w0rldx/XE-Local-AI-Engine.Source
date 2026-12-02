import { Button, Text } from "@mantine/core";
import { useTranslation } from "react-i18next";

/**
 * Said beside a coverage note when offset paging tore the loaded pages: a run started or was deleted between two page
 * reads, so a run may be missing or counted under a stale total. Nothing re-reads on its own; the operator reloads.
 */
export function BenchmarkRunsTornNote({ onReload }: { readonly onReload: () => void }) {
	const { t } = useTranslation();
	return (
		<>
			<Text size="sm" c="orange" data-testid="benchmark-runs-torn">
				{t("pages.benchmarks.rank.torn", "The run list changed while loading, so these figures may be incomplete.")}
			</Text>
			<Button variant="subtle" size="xs" onClick={() => onReload()} data-testid="benchmark-runs-reload">
				{t("pages.benchmarks.rank.reload", "Reload")}
			</Button>
		</>
	);
}
