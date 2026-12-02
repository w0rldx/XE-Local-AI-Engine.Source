// @vitest-environment jsdom

import { cleanup, fireEvent, screen, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import BenchmarkCharts from "@/features/benchmarks/components/BenchmarkCharts";
import type { BenchmarkRunSummary } from "@/features/benchmarks/models/BenchmarkModels";
import { noBenchmarkLaunchFacts } from "@/features/benchmarks/models/BenchmarkModels";
import { benchmarkFidelityFixture, benchmarkRunSummaryFixture } from "@/features/benchmarks/test/BenchmarkTestFixtures";
import { renderWithProviders } from "@/test/RenderWithProviders";

// The REAL scatter renders; the wrapper only records the series names it was handed. jsdom lays the chart out at 0x0,
// so the library draws no legend of its own here: a cohort label the operator can read must come from the page.
const seriesNames = vi.hoisted(() => [] as string[]);
vi.mock("@mantine/charts", async (importOriginal) => {
	const charts = await importOriginal<typeof import("@mantine/charts")>();
	return {
		...charts,
		ScatterChart: (props: React.ComponentProps<typeof charts.ScatterChart>) => {
			seriesNames.push(...props.data.map((series) => series.name));
			return <charts.ScatterChart {...props} />;
		},
	};
});

const legendRows = (testId: string): string[] =>
	within(screen.getByTestId(testId))
		.getAllByRole("listitem")
		.map((row) => row.textContent ?? "");

const run = (overrides: Partial<BenchmarkRunSummary> = {}): BenchmarkRunSummary =>
	benchmarkRunSummaryFixture({ primaryLaunch: { ...noBenchmarkLaunchFacts, kvCacheType: "q8_0" }, ...overrides });

describe("BenchmarkCharts", () => {
	afterEach(() => {
		cleanup();
		seriesNames.length = 0;
	});

	it("says there is nothing to chart rather than drawing empty axes", () => {
		renderWithProviders(<BenchmarkCharts runs={[run({ primaryStatus: "Failed" })]} />);

		expect(screen.getByTestId("benchmark-charts").textContent).toContain("No measured runs to chart yet.");
		expect(screen.queryByTestId("benchmark-chart-throughput")).toBeNull();
	});

	it("draws the throughput and speed panels from measured runs", () => {
		renderWithProviders(
			<BenchmarkCharts runs={[run({ id: "a", tokensPerSecond: 24 }), run({ id: "b", tokensPerSecond: 26 })]} />,
		);

		expect(screen.getByTestId("benchmark-chart-throughput")).toBeTruthy();
		expect(screen.getByTestId("benchmark-chart-speed")).toBeTruthy();
		expect(screen.getByTestId("benchmark-chart-ttft")).toBeTruthy();
	});

	// Prefill/decode is tokens per second and time-to-first-token is milliseconds. They are two panels rather than
	// three bars on one axis, because two scales on one axis makes every comparison drawn on it meaningless.
	it("keeps latency on its own axis, not beside the tok/s bars", () => {
		renderWithProviders(<BenchmarkCharts runs={[run()]} />);

		expect(screen.getByTestId("benchmark-chart-speed")).not.toBe(screen.getByTestId("benchmark-chart-ttft"));
	});

	it("draws a perplexity panel once a model has two measured quants", () => {
		const quant = (name: string, mean: number) =>
			run({
				id: name,
				primaryModelName: `unsloth/model:${name}`,
				modelGroupKey: "unsloth/model",
				fidelity: benchmarkFidelityFixture({ perplexityMean: mean }),
			});
		renderWithProviders(<BenchmarkCharts runs={[quant("Q4_K_M", 6.7977), quant("Q3_K_XL", 6.9497)]} />);

		expect(screen.getByTestId("benchmark-chart-perplexity")).toBeTruthy();
		// Nothing measured KLD, so no KLD panel is drawn rather than one with empty bars.
		expect(screen.queryByTestId("benchmark-chart-kld")).toBeNull();
	});

	// Ten and 200 chunks are two panels of one model; only the caption can tell the operator which is which.
	it("captions each perplexity panel with the base model and what it was measured over", () => {
		const quant = (name: string, chunks: number) =>
			run({
				id: `${name}-${chunks}`,
				primaryModelName: `unsloth/model:${name}`,
				modelGroupKey: "unsloth/model",
				fidelity: benchmarkFidelityFixture({ perplexityChunks: chunks }),
			});
		renderWithProviders(
			<BenchmarkCharts runs={[quant("Q4_K_M", 10), quant("Q8_0", 10), quant("Q4_K_M", 200), quant("Q8_0", 200)]} />,
		);

		expect(screen.getAllByText("Perplexity per quant — unsloth/model")).toHaveLength(2);
		for (const chunks of [10, 200]) {
			expect(
				screen.getByText(
					`Measured over ${chunks} chunks at a 512-token window (wikitext2-raw-test@abc123def456). Display only — fidelity never ranks a run.`,
				),
			).toBeTruthy();
		}
	});

	// A sweep's cohorts differ only in budget, so without it two legend rows would read the same.
	it("names the budget in the throughput legend once the cohorts froze more than one", () => {
		renderWithProviders(
			<BenchmarkCharts
				runs={[
					run({ id: "a", reasoningBudgetTokens: 256, tokensPerSecond: 24 }),
					run({ id: "b", reasoningBudgetTokens: 4096, tokensPerSecond: 20 }),
				]}
			/>,
		);

		expect(legendRows("benchmark-chart-throughput-legend")).toEqual([
			"A · model.gguf · 256 thinking tokens",
			"B · model.gguf · 4096 thinking tokens",
		]);
	});

	it("hides the reasoning-budget line while every run carries the same budget", () => {
		renderWithProviders(
			<BenchmarkCharts
				runs={[
					run({ id: "a", reasoningBudgetTokens: 2048, qualityScore: 70 }),
					run({ id: "b", reasoningBudgetTokens: 2048, qualityScore: 80 }),
				]}
			/>,
		);

		expect(screen.queryByTestId("benchmark-chart-reasoning-budget")).toBeNull();
	});

	// The listing carries the frozen budget, so a budget sweep charts with no run selected for comparison.
	it("draws the reasoning-budget line from the run list once the budget varies", () => {
		renderWithProviders(
			<BenchmarkCharts
				runs={[
					run({ id: "a", reasoningBudgetTokens: 1024, qualityScore: 60 }),
					run({ id: "b", reasoningBudgetTokens: 4096, qualityScore: 90 }),
				]}
			/>,
		);

		expect(screen.getByTestId("benchmark-chart-reasoning-budget")).toBeTruthy();
	});

	// Two KV types swept over the same budgets are two experiments; one line through both would zig-zag between them.
	it("draws the reasoning-budget panel as one named series per cohort", () => {
		const f16 = { primaryLaunch: { ...noBenchmarkLaunchFacts, kvCacheType: "f16" } };
		renderWithProviders(
			<BenchmarkCharts
				runs={[
					run({ id: "a", reasoningBudgetTokens: 1024, qualityScore: 60 }),
					run({ id: "b", reasoningBudgetTokens: 4096, qualityScore: 90 }),
					run({ id: "c", reasoningBudgetTokens: 1024, qualityScore: 40, ...f16 }),
					run({ id: "d", reasoningBudgetTokens: 4096, qualityScore: 50, ...f16 }),
				]}
			/>,
		);

		expect(screen.getByTestId("benchmark-chart-reasoning-budget")).toBeTruthy();
		expect(legendRows("benchmark-chart-reasoning-budget-legend")).toEqual(["A · model.gguf · q8_0", "B · model.gguf · f16"]);
	});

	// The chart library's legend splits a series name on dots and keeps the last segment, so `alpha.gguf` and
	// `beta.gguf` would both read `gguf`, and a spread label would lose everything before its last decimal.
	it("names each scatter series by a dot-free key and renders the full cohort label beside the plot", () => {
		const model = (name: string) => ({ primaryModelName: name, modelContentFingerprint: `v1:${name}` });
		renderWithProviders(
			<BenchmarkCharts
				runs={[
					run({ id: "a1", repeatIndex: 1, ...model("alpha.gguf") }),
					run({
						id: "a2",
						repeatIndex: 2,
						...model("alpha.gguf"),
						throughput: { ...run().throughput, generationTokensPerSecond: 26 },
					}),
					run({ id: "b1", reasoningBudgetTokens: 1024, qualityScore: 60, ...model("beta.gguf") }),
					run({ id: "b2", reasoningBudgetTokens: 4096, qualityScore: 90, ...model("beta.gguf") }),
				]}
			/>,
		);

		expect(seriesNames.length).toBeGreaterThan(0);
		expect(seriesNames.filter((name) => name.includes("."))).toEqual([]);
		expect(legendRows("benchmark-chart-throughput-legend")).toEqual([
			"A · alpha.gguf — 25.0 ± 1.4 (n=2)",
			"B · beta.gguf · 1024 thinking tokens",
			"C · beta.gguf · 4096 thinking tokens",
		]);
		expect(legendRows("benchmark-chart-reasoning-budget-legend")).toEqual(["A · beta.gguf"]);
	});

	// Every panel is computed over the loaded pages only, so n and the means move as more load; the card says so.
	it("says the charts cover only the loaded runs while more exist", () => {
		renderWithProviders(<BenchmarkCharts runs={[run()]} totalCount={250} />);

		expect(screen.getByTestId("benchmark-charts-partial").textContent).toBe("These charts cover the 1 loaded runs of 250.");
	});

	// Older measured runs can sit on a page not loaded yet, so "nothing to chart" alone would be wrong; and a suite's
	// combinations view hides the run list and its pager, so the charts offer the next page themselves.
	it("keeps the coverage note and a way to load more on the empty branch", () => {
		const onLoadMore = vi.fn();
		renderWithProviders(<BenchmarkCharts runs={[run({ primaryStatus: "Failed" })]} totalCount={250} onLoadMore={onLoadMore} />);

		expect(screen.getByTestId("benchmark-charts").textContent).toContain("No measured runs to chart yet.");
		expect(screen.getByTestId("benchmark-charts-partial").textContent).toBe("These charts cover the 1 loaded runs of 250.");
		fireEvent.click(screen.getByTestId("benchmark-charts-load-more"));
		expect(onLoadMore).toHaveBeenCalledTimes(1);
	});

	it("adds no coverage note once every run is loaded", () => {
		renderWithProviders(<BenchmarkCharts runs={[run()]} totalCount={1} />);

		expect(screen.queryByTestId("benchmark-charts-partial")).toBeNull();
		expect(screen.queryByTestId("benchmark-runs-torn")).toBeNull();
	});

	// A torn page set can count as complete (three runs of a latest total of three with one run on no page): the charts
	// still draw what is loaded, under a note that says so and a reload.
	it("keeps the coverage note and offers a reload when the loaded pages disagree", () => {
		const onReload = vi.fn();
		renderWithProviders(<BenchmarkCharts runs={[run()]} totalCount={1} onReload={onReload} />);

		expect(screen.getByTestId("benchmark-charts-partial").textContent).toBe("These charts cover the 1 loaded runs of 1.");
		expect(screen.getByTestId("benchmark-runs-torn").textContent).toBe(
			"The run list changed while loading, so these figures may be incomplete.",
		);
		expect(screen.getByTestId("benchmark-chart-throughput-legend")).toBeTruthy();
		fireEvent.click(screen.getByTestId("benchmark-runs-reload"));
		expect(onReload).toHaveBeenCalledTimes(1);
	});
});
