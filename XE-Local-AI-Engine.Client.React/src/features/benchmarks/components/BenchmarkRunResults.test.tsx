// @vitest-environment jsdom

import { fireEvent, screen } from "@testing-library/react";
import i18next from "i18next";
import { describe, expect, it, vi } from "vitest";

import { BenchmarkRunResults } from "@/features/benchmarks/components/BenchmarkRunResults";
import type { BenchmarksPageController } from "@/features/benchmarks/hooks/useBenchmarksPageController";
import { renderWithProviders } from "@/test/RenderWithProviders";

// Only what the no-rows branch reads: the page controller is a hook aggregate, and its other members belong to the rows.
const controller = (isTorn: boolean, reload: () => void) =>
	({
		t: i18next.t.bind(i18next),
		runsQuery: { data: { items: [], cohort: null, totalCount: 1, isTorn }, reload },
		runs: [],
		selectedRunIds: [],
	}) as unknown as BenchmarksPageController;

describe("BenchmarkRunResults", () => {
	// A total read across a last-run delete can come with no rows: the set is torn, and the reload must still be offered.
	it("offers the reload for a torn read that loaded no row", () => {
		const reload = vi.fn();
		renderWithProviders(<BenchmarkRunResults controller={controller(true, reload)} />);

		expect(screen.getByTestId("benchmark-runs-torn")).toBeTruthy();
		fireEvent.click(screen.getByTestId("benchmark-runs-reload"));
		expect(reload).toHaveBeenCalledTimes(1);
	});

	it("shows nothing for a consistent read with no rows", () => {
		renderWithProviders(<BenchmarkRunResults controller={controller(false, vi.fn())} />);

		expect(screen.queryByTestId("benchmark-runs-torn")).toBeNull();
	});
});
