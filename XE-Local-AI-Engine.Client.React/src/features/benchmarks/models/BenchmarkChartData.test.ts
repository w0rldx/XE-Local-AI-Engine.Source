import i18n from "i18next";
import { describe, expect, it, vi } from "vitest";

import {
	benchmarkRunLabel,
	fidelityBarSeries,
	hasChartableRuns,
	reasoningBudgetSeries,
	speedBarSeries,
	throughputScatterSeries,
} from "@/features/benchmarks/models/BenchmarkChartData";
import type { BenchmarkRunSummary } from "@/features/benchmarks/models/BenchmarkModels";
import { noBenchmarkLaunchFacts } from "@/features/benchmarks/models/BenchmarkModels";
import { benchmarkFidelityFixture, benchmarkRunSummaryFixture } from "@/features/benchmarks/test/BenchmarkTestFixtures";

// What these assert is not the arithmetic — it is which runs are allowed to become a point. A chart that plots a
// warm-up, a failed run or two incomparable measurements on one axis is wrong in a way no amount of styling fixes.

const run = (overrides: Partial<BenchmarkRunSummary> = {}): BenchmarkRunSummary =>
	benchmarkRunSummaryFixture({ primaryLaunch: { ...noBenchmarkLaunchFacts, kvCacheType: "q8_0" }, ...overrides });
const t = i18n.t;
const timed = (generationTokensPerSecond: number | null, ttftMs = 180) => ({
	...benchmarkRunSummaryFixture().throughput,
	generationTokensPerSecond,
	ttftMs,
});

describe("hasChartableRuns", () => {
	it("is false when nothing succeeded", () => {
		expect(hasChartableRuns([run({ primaryStatus: "Failed" }), run({ primaryStatus: "Queued" })])).toBe(false);
	});

	it("is false when the only succeeded run is a warm-up", () => {
		expect(hasChartableRuns([run({ isWarmup: true })])).toBe(false);
	});

	it("is true for one succeeded measured run", () => {
		expect(hasChartableRuns([run()])).toBe(true);
	});
});

describe("throughputScatterSeries", () => {
	it("groups points by repeat cohort and orders them by repeat index", () => {
		const series = throughputScatterSeries(
			[
				run({ id: "b", repeatGroupId: "g", repeatIndex: 2, throughput: timed(26) }),
				run({ id: "a", repeatGroupId: "g", repeatIndex: 1, throughput: timed(24) }),
			],
			t,
		);

		expect(series).toHaveLength(1);
		expect(series[0]?.points.map((point) => point.repeat)).toEqual([1, 2]);
		expect(series[0]?.stats).toMatchObject({ count: 2 });
	});

	// A warm-up is the first-launch cost the repeats after it were meant not to pay: plotting it would show the spread
	// of the very thing being controlled for.
	it("leaves out warm-ups and runs that never succeeded", () => {
		const series = throughputScatterSeries(
			[
				run({ id: "warm", repeatGroupId: "g", repeatIndex: 0, isWarmup: true, throughput: timed(8) }),
				run({ id: "dead", repeatGroupId: "g", repeatIndex: 1, primaryStatus: "Failed", throughput: timed(9) }),
				run({ id: "real", repeatGroupId: "g", repeatIndex: 2, throughput: timed(24) }),
			],
			t,
		);

		expect(series[0]?.points.map((point) => point.runId)).toEqual(["real"]);
	});

	// Two runs of one model on different launch arguments are two different experiments; one cloud over both would
	// report a spread that is really a configuration difference.
	it("keeps two KV-cache types of one model in separate cohorts", () => {
		const series = throughputScatterSeries(
			[
				run({ id: "q8", primaryLaunch: { ...noBenchmarkLaunchFacts, kvCacheType: "q8_0" } }),
				run({ id: "f16", primaryLaunch: { ...noBenchmarkLaunchFacts, kvCacheType: "f16" } }),
			],
			t,
		);

		expect(series.map((cohort) => cohort.label)).toEqual(["model.gguf · q8_0", "model.gguf · f16"]);
	});

	// Without native decode timings the node stores all tokens over the whole run, prefill included; on a decode axis
	// that figure would be a speed the model never decoded at.
	it("plots decode from native timings only and leaves an end-to-end figure off the axis", () => {
		const series = throughputScatterSeries(
			[
				run({ id: "native", repeatIndex: 1, tokensPerSecond: 24, throughput: timed(24) }),
				run({ id: "blended", repeatIndex: 2, tokensPerSecond: 9, throughput: timed(null) }),
			],
			t,
		);

		expect(series[0]?.points.map((point) => [point.runId, point.generationTokensPerSecond])).toEqual([["native", 24]]);
		expect(series[0]?.stats).toMatchObject({ count: 1, mean: 24 });
	});

	it("keeps two budgets of one otherwise identical run in separate cohorts, each carrying its budget", () => {
		const series = throughputScatterSeries(
			[run({ id: "low", reasoningBudgetTokens: 256 }), run({ id: "high", reasoningBudgetTokens: 4096 })],
			t,
		);

		expect(series.map((cohort) => [cohort.label, cohort.stats?.count])).toEqual([
			["model.gguf · 256 thinking tokens", 1],
			["model.gguf · 4096 thinking tokens", 1],
		]);
	});

	// Two prompts are two experiments: a short question and a long-context probe are no two-sample spread.
	it("plots each task item as its own cohort, named by its item", () => {
		const series = throughputScatterSeries(
			[
				run({ id: "short", taskItemId: "i1", taskItemIndex: 0, throughput: timed(80) }),
				run({ id: "long", taskItemId: "i2", taskItemIndex: 1, throughput: timed(30) }),
			],
			t,
		);

		expect(series.map((cohort) => [cohort.label, cohort.stats?.count])).toEqual([
			["model.gguf · item 1", 1],
			["model.gguf · item 2", 1],
		]);
	});

	// Duplicate agent names exist; two definitions at one version must still read as two cohorts.
	it("tells apart two agents that share a name and version by their id", () => {
		const series = throughputScatterSeries(
			[run({ id: "a", agentDefinitionId: "aaaaaaaa-1" }), run({ id: "b", agentDefinitionId: "bbbbbbbb-2" })],
			t,
		);

		expect(series.map((cohort) => cohort.label)).toEqual(["model.gguf · agent aaaaaaaa", "model.gguf · agent bbbbbbbb"]);
	});

	// One agent at one version, offered different tools: the digest is the only facet left that tells them apart.
	it("tells apart two tool offers of one agent version, and a legacy run, by the offer digest", () => {
		const series = throughputScatterSeries(
			[
				run({ id: "a", toolOfferDigest: "aaaaaaaa1111" }),
				run({ id: "b", toolOfferDigest: "bbbbbbbb2222" }),
				run({ id: "legacy", toolOfferDigest: null }),
			],
			t,
		);

		expect(series.map((cohort) => cohort.label)).toEqual([
			"model.gguf · tools aaaaaaaa",
			"model.gguf · tools bbbbbbbb",
			"model.gguf",
		]);
	});

	// The one-sample summary is kept; refusing to PRINT "± 0 (n=1)" is `formatStatSummary`'s job, and keeping the two
	// apart is what lets the chart label a lone point with its value and a cohort with its spread.
	it("keeps a one-sample summary rather than nulling it", () => {
		expect(throughputScatterSeries([run()], t)[0]?.stats).toMatchObject({ count: 1, stdDev: 0 });
	});
});

/** Runs `work`, counting every callback the array search and filter methods invoke meanwhile: the comparisons it made. */
function countArrayScans<T>(work: () => T): { result: T; scans: number } {
	let scans = 0;
	const spies = (["some", "every", "find", "findIndex", "filter"] as const).map((method) => {
		const original = Array.prototype[method] as (this: unknown[], callback: (...args: unknown[]) => unknown) => unknown;
		return vi.spyOn(Array.prototype, method).mockImplementation(function (
			this: unknown[],
			callback: (...args: unknown[]) => unknown,
		) {
			return original.call(this, (...args: unknown[]) => {
				scans += 1;
				return callback(...args);
			});
		} as never);
	});
	try {
		const result = work();
		return { result, scans };
	} finally {
		for (const spy of spies) {
			spy.mockRestore();
		}
	}
}

describe("cohort labels", () => {
	// Every facet pass used to scan every caption for each caption: a thousand distinct ones was ~11 million comparisons
	// before the chart kept six. Indexed by caption, the work grows with the cohort count, not its square.
	it("names many distinct cohorts without comparing each caption against every other", () => {
		const runs = Array.from({ length: 1000 }, (_, index) =>
			run({ id: `r${index}`, primaryModelName: `model-${index}.gguf`, throughput: timed(20) }),
		);

		const { result, scans } = countArrayScans(() => throughputScatterSeries(runs, t));

		expect(result).toHaveLength(1000);
		expect(scans).toBeLessThan(100 * runs.length);
	});

	// The cohort key carries the task item's id, the caption only its index and input hash: an item deleted and
	// recreated identically at the same index is a second cohort that every readable facet calls the same.
	it("never gives two cohorts the same caption", () => {
		const item = { taskItemIndex: 1, taskInputHash: "sha256:0123456789abcdef", throughput: timed(20) };
		const series = throughputScatterSeries(
			[run({ id: "old", taskItemId: "item-old", ...item }), run({ id: "new", taskItemId: "item-new", ...item })],
			t,
		);

		expect(series).toHaveLength(2);
		expect(new Set(series.map((cohort) => cohort.label)).size).toBe(2);
	});

	// The runs arrive newest first, so a new repeat of the older cohort reorders them. Numbered in arrival order, the
	// two cohorts would trade "#1" and "#2" and the chart would rename both without either having changed.
	it("numbers cohorts that share a caption the same way whatever order their runs arrive in", () => {
		const item = { taskItemIndex: 1, taskInputHash: "sha256:0123456789abcdef", throughput: timed(20) };
		const runs = [run({ id: "old", taskItemId: "item-old", ...item }), run({ id: "new", taskItemId: "item-new", ...item })];
		const captions = (ordered: BenchmarkRunSummary[]) =>
			Object.fromEntries(throughputScatterSeries(ordered, t).map((cohort) => [cohort.key, cohort.label]));

		const forward = captions(runs);

		expect(new Set(Object.values(forward)).size).toBe(2);
		expect(captions(runs.toReversed())).toEqual(forward);
	});

	// An eight-character id prefix is all a caption shows, so two ids sharing it still need telling apart.
	it("tells apart two agents whose ids share the shown prefix", () => {
		const series = throughputScatterSeries(
			[
				run({ id: "a", agentDefinitionId: "agent-1234-aaaa", throughput: timed(20) }),
				run({ id: "b", agentDefinitionId: "agent-1234-bbbb", throughput: timed(21) }),
			],
			t,
		);

		expect(series).toHaveLength(2);
		expect(new Set(series.map((cohort) => cohort.label)).size).toBe(2);
	});
});

describe("speedBarSeries", () => {
	it("averages each cohort's prefill, decode and latency", () => {
		const bars = speedBarSeries([run({ id: "a", throughput: timed(20, 100) }), run({ id: "b", throughput: timed(30, 200) })], t);

		expect(bars).toHaveLength(1);
		expect(bars[0]?.generationTokensPerSecond).toBe(25);
		expect(bars[0]?.ttftMs).toBe(150);
	});

	// A bar averaging a model's Q3 and Q8 would report a speed neither quant has.
	it("keeps two quants of one model apart", () => {
		const bars = speedBarSeries([run({ id: "a", primaryModelName: "m:Q3" }), run({ id: "b", primaryModelName: "m:Q8" })], t);

		expect(bars.map((bar) => bar.label).sort()).toEqual(["m Q3", "m Q8"]);
	});

	// One bar is one controlled experiment: a KV type, an agent variant, a launch, a repeat mode or a budget that differs
	// makes a second bar, named by what differs, rather than a mean across two configurations.
	it("keeps every cohort member apart and names the bars by what differs", () => {
		const launch = (identity: string) => ({ ...noBenchmarkLaunchFacts, kvCacheType: "q8_0", effectiveLaunchIdentity: identity });
		const bars = speedBarSeries(
			[
				run({ id: "base", primaryLaunch: launch("aaaaaaaa11"), throughput: timed(20) }),
				run({ id: "f16", primaryLaunch: { ...launch("aaaaaaaa11"), kvCacheType: "f16" }, throughput: timed(30) }),
				run({ id: "agent", primaryLaunch: launch("aaaaaaaa11"), agentDefinitionId: "agent-2", agentName: "terse" }),
				run({ id: "launch", primaryLaunch: launch("bbbbbbbb22") }),
				run({ id: "mode", primaryLaunch: launch("aaaaaaaa11"), repeatMode: "AnswerVariance" }),
				run({ id: "budget", primaryLaunch: launch("aaaaaaaa11"), reasoningBudgetTokens: 256 }),
			],
			t,
		);

		expect(bars).toHaveLength(6);
		expect(new Set(bars.map((bar) => bar.label)).size).toBe(6);
		expect(bars.find((bar) => bar.label.includes("f16"))?.generationTokensPerSecond).toBe(30);
		expect(bars.map((bar) => bar.label)).toContain("model.gguf · f16");
		expect(bars.map((bar) => bar.label)).toContain("model.gguf · q8_0 · terse v1");
		expect(bars.map((bar) => bar.label)).toContain("model.gguf · q8_0 · agent v1 · Throughput · no budget · launch bbbbbbbb");
	});

	// A bar is one configuration over the suite's items; a second temperature or agent revision is a second bar.
	it("pools a configuration's task items into one bar and keeps temperatures and agent versions apart", () => {
		const bars = speedBarSeries(
			[
				run({ id: "i1", taskItemId: "i1", taskItemIndex: 0, samplingTemperature: 0.2, throughput: timed(20) }),
				run({ id: "i2", taskItemId: "i2", taskItemIndex: 1, samplingTemperature: 0.2, throughput: timed(30) }),
				run({ id: "hot", taskItemId: "i1", taskItemIndex: 0, samplingTemperature: 1 }),
				run({ id: "v2", taskItemId: "i1", taskItemIndex: 0, samplingTemperature: 0.2, agentVersion: 2 }),
			],
			t,
		);

		expect(bars.map((bar) => bar.label)).toEqual([
			"model.gguf · agent v1 · temperature 0.2",
			"model.gguf · agent v1 · temperature 1",
			"model.gguf · agent v2",
		]);
		expect(bars[0]?.generationTokensPerSecond).toBe(25);
	});

	// Grouping appends to a bucket it owns; re-storing a copied bucket per run made long histories quadratic.
	it("groups a long history without re-storing its bucket per run", () => {
		const runs = Array.from({ length: 500 }, (_, index) => run({ id: `r${index}` }));
		const set = vi.spyOn(Map.prototype, "set");
		try {
			expect(speedBarSeries(runs, t)).toHaveLength(1);
			expect(set.mock.calls.length).toBeLessThan(50);
		} finally {
			set.mockRestore();
		}
	});

	// The fallback the node stores without native timings includes prefill; it is never a decode bar.
	it("takes decode from native timings only", () => {
		const bars = speedBarSeries([run({ tokensPerSecond: 9, throughput: timed(null) })], t);

		expect(bars[0]?.generationTokensPerSecond).toBeNull();
	});

	it("reports null rather than zero for a metric no run measured", () => {
		const throughput = { ...benchmarkRunSummaryFixture().throughput, ttftMs: null };
		expect(speedBarSeries([run({ throughput })], t)[0]?.ttftMs).toBeNull();
	});
});

describe("fidelityBarSeries", () => {
	const quantRun = (quant: string, mean: number, overrides = {}) =>
		run({
			id: quant,
			primaryModelName: `unsloth/model:${quant}`,
			modelGroupKey: "unsloth/model",
			fidelity: benchmarkFidelityFixture({ perplexityMean: mean, ...overrides }),
		});

	it("puts a model's quants in one group, one bar each", () => {
		const groups = fidelityBarSeries([quantRun("Q4_K_M", 6.7977), quantRun("UD-Q3_K_XL", 6.9497)], t);

		expect(groups).toHaveLength(1);
		expect(groups[0]?.bars.map((bar) => bar.quant)).toEqual(["Q4_K_M", "UD-Q3_K_XL"]);
		expect(groups[0]?.bars.map((bar) => bar.perplexityMean)).toEqual([6.7977, 6.9497]);
	});

	// Perplexity compares at a fixed window over fixed bytes and nowhere else, so a run measured differently is not a
	// bar in the same panel — it is a different question.
	it("splits a group when the corpus or the window differ", () => {
		const groups = fidelityBarSeries(
			[quantRun("Q4_K_M", 6.79), quantRun("Q8_0", 6.6, { perplexityCorpusId: "wikitext2-raw-test@999999999999" })],
			t,
		);

		expect(groups).toHaveLength(0);
	});

	// Ten and 200 chunks of one corpus are two amounts of text, not two measurements of one thing.
	it("splits a group when the measured chunk count differs", () => {
		const groups = fidelityBarSeries([quantRun("Q4_K_M", 6.79), quantRun("Q8_0", 6.6, { perplexityChunks: 10 })], t);

		expect(groups).toHaveLength(0);
	});

	// The newer run of a build may carry perplexity only; its comparable KLD sits on an older run of the same build.
	it("takes the KLD from the cohort's comparable run, not from the perplexity representative", () => {
		const newer = quantRun("Q4_K_M", 6.8, { kldState: "none", kldMean: null });
		const older = { ...quantRun("Q4_K_M", 6.81, { kldState: "ok", kldMean: 0.012 }), id: "older" };

		const groups = fidelityBarSeries([newer, older, quantRun("Q8_0", 6.6)], t);

		expect(groups[0]?.bars.map((bar) => [bar.quant, bar.perplexityMean, bar.kldMean])).toEqual([
			["Q4_K_M", 6.8, 0.012],
			["Q8_0", 6.6, null],
		]);
	});

	// Two quants at 10 and at 200 chunks are two panels of one model: the caption names the model alone and says what
	// each panel was measured over.
	it("names a group by its base model and carries what it was measured over", () => {
		const groups = fidelityBarSeries(
			[
				quantRun("Q4_K_M", 6.8, { perplexityChunks: 10 }),
				quantRun("Q8_0", 6.6, { perplexityChunks: 10 }),
				{ ...quantRun("Q4_K_M", 6.79), id: "q4-200" },
				{ ...quantRun("Q8_0", 6.59), id: "q8-200" },
			],
			t,
		);

		expect(groups.map((group) => [group.label, group.measurement])).toEqual([
			["unsloth/model", "Measured over 10 chunks at a 512-token window (wikitext2-raw-test@abc123def456)."],
			["unsloth/model", "Measured over 200 chunks at a 512-token window (wikitext2-raw-test@abc123def456)."],
		]);
	});

	it("drops a group with a single quant, which answers no comparison", () => {
		expect(fidelityBarSeries([quantRun("Q4_K_M", 6.79)], t)).toHaveLength(0);
	});

	it("plots a comparable KLD and withholds a stale one", () => {
		const groups = fidelityBarSeries(
			[
				quantRun("Q4_K_M", 6.79, { kldState: "ok", kldMean: 0.012 }),
				quantRun("Q8_0", 6.6, { kldState: "kld-stale", kldMean: 0.004 }),
			],
			t,
		);

		expect(groups[0]?.bars.map((bar) => bar.kldMean)).toEqual([0.012, null]);
	});

	// A reinstalled model or a repointed tag keeps its quant tag and changes its weights; two KV types replay two
	// placements. Either way the same tag is two measurements, so it is two bars, each named by what differs.
	it("keeps two builds and two KV types of one quant tag as separate, named bars", () => {
		const rebuilt = { ...quantRun("Q4_K_M", 6.9), id: "rebuilt", modelContentFingerprint: "v1:abcdef0123456789" };
		const f16 = { ...quantRun("Q4_K_M", 6.7), id: "f16", primaryLaunch: { ...noBenchmarkLaunchFacts, kvCacheType: "f16" } };

		const groups = fidelityBarSeries([quantRun("Q4_K_M", 6.8), rebuilt, f16], t);

		expect(groups[0]?.bars.map((bar) => [bar.quant, bar.perplexityMean])).toEqual([
			["Q4_K_M · q8_0 · build test", 6.8],
			["Q4_K_M · q8_0 · build abcdef01", 6.9],
			["Q4_K_M · f16", 6.7],
		]);
	});

	// Fidelity is measured once per build and placement, so its repeats are one measurement, not more bars.
	it("draws one bar for the repeats of one build", () => {
		const repeat = { ...quantRun("Q4_K_M", 6.81), id: "repeat", repeatIndex: 2 };

		const groups = fidelityBarSeries([quantRun("Q4_K_M", 6.8), repeat, quantRun("Q8_0", 6.6)], t);

		expect(groups[0]?.bars.map((bar) => [bar.quant, bar.perplexityMean])).toEqual([
			["Q4_K_M", 6.8],
			["Q8_0", 6.6],
		]);
	});
});

describe("reasoningBudgetSeries", () => {
	const scored = (id: string, budget: number | null, quality: number | null, overrides: Partial<BenchmarkRunSummary> = {}) =>
		benchmarkRunSummaryFixture({ id, reasoningBudgetTokens: budget, qualityScore: quality, ...overrides });

	it("is empty while every run carries the same budget, which is the ordinary case", () => {
		expect(reasoningBudgetSeries([scored("a", 2048, 70), scored("b", 2048, 80)], t)).toEqual([]);
	});

	it("orders the points by budget once it varies", () => {
		const series = reasoningBudgetSeries([scored("a", 4096, 90), scored("b", 1024, 60), scored("c", 2048, 75)], t);

		expect(series).toHaveLength(1);
		expect(series[0]?.label).toBe("model.gguf");
		expect(series[0]?.points.map((point) => [point.reasoningBudgetTokens, point.qualityScore])).toEqual([
			[1024, 60],
			[2048, 75],
			[4096, 90],
		]);
	});

	it("leaves out a run with no budget or no score rather than plotting it at zero", () => {
		expect(reasoningBudgetSeries([scored("a", 1024, 60), scored("b", 4096, null), scored("c", null, 90)], t)).toEqual([]);
	});

	// Only the budget may vary along a series: two items or two temperatures at two budgets are no budget sweep.
	it("draws no series when the budget changes together with the item or the temperature", () => {
		expect(
			reasoningBudgetSeries(
				[
					scored("a", 1024, 60, { taskItemId: "i1", taskItemIndex: 0 }),
					scored("b", 4096, 90, { taskItemId: "i2", taskItemIndex: 1 }),
					scored("c", 1024, 60, { samplingTemperature: 0.2 }),
					scored("d", 4096, 90, { samplingTemperature: 1 }),
				],
				t,
			),
		).toEqual([]);
	});

	// Two models swept over the same budgets are two curves; one line through both would zig-zag between models.
	it("draws one series per cohort, the budget left out of its name", () => {
		const other = { primaryModelName: "other.gguf", modelContentFingerprint: "v1:other" };
		const series = reasoningBudgetSeries(
			[
				scored("a", 1024, 60),
				scored("b", 4096, 90),
				scored("c", 1024, 20, other),
				scored("d", 4096, 30, other),
				// A cohort frozen at one budget answers nothing about the budget, so it is no series.
				scored("e", 1024, 50, { primaryLaunch: { ...noBenchmarkLaunchFacts, kvCacheType: "f16" } }),
			],
			t,
		);

		expect(series.map((cohort) => [cohort.label, cohort.points.map((point) => point.qualityScore)])).toEqual([
			["model.gguf", [60, 90]],
			["other.gguf", [20, 30]],
		]);
	});
});

describe("benchmarkRunLabel", () => {
	it("names the base model with its quant tag", () => {
		expect(benchmarkRunLabel(run({ primaryModelName: "unsloth/model:Q4_K_M" }))).toBe("unsloth/model Q4_K_M");
	});

	it("falls back to the whole name when it carries no quant", () => {
		expect(benchmarkRunLabel(run({ primaryModelName: "model.gguf" }))).toBe("model.gguf");
	});
});
