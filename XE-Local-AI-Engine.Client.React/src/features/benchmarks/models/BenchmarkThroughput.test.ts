import { describe, expect, it } from "vitest";

import type { BenchmarkRunSummary, BenchmarkRunThroughput } from "@/features/benchmarks/models/BenchmarkModels";
import {
	benchmarkConfigurationKey,
	benchmarkHeadlineSpeed,
	benchmarkRepeatCohortKey,
	benchmarkRepeatStats,
	formatLatencyMs,
	formatStatSummary,
	formatTokensPerSecond,
	hasThroughputBreakdown,
	throughputEvidenceEntries,
} from "@/features/benchmarks/models/BenchmarkThroughput";
import { benchmarkRunSummaryFixture } from "@/features/benchmarks/test/BenchmarkTestFixtures";

const noBenchmarkRunThroughput: BenchmarkRunThroughput = {
	ttftMs: null,
	promptTokens: null,
	promptTokensPerSecond: null,
	generationTokens: null,
	generationTokensPerSecond: null,
	cachedPromptTokens: null,
	segmentCount: null,
};

describe("BenchmarkThroughput", () => {
	// An unmeasured number is a dash, never a zero: a run whose runtime reported no timings must not read as a run that
	// measured zero tokens per second.
	it("renders an absent measurement as a dash rather than a number", () => {
		expect(formatTokensPerSecond(null)).toBe("—");
		expect(formatLatencyMs(null)).toBe("—");
	});

	it("keeps sub-second latencies in milliseconds and longer ones in seconds", () => {
		expect(formatLatencyMs(180.4)).toBe("180 ms");
		expect(formatLatencyMs(2500)).toBe("2.50 s");
		expect(formatTokensPerSecond(24.31)).toBe("24.3 tok/s");
	});

	it("reports a run with no timings as having no breakdown to show", () => {
		expect(hasThroughputBreakdown(noBenchmarkRunThroughput)).toBe(false);
		expect(hasThroughputBreakdown({ ...noBenchmarkRunThroughput, ttftMs: 12 })).toBe(true);
	});

	// The compare view diffs these entries with the launch-evidence machinery, so every member must appear as its own
	// prefixed row — a field missing here is a difference the compare table silently would not report.
	it("exposes every member as a prefixed comparable entry", () => {
		const entries = throughputEvidenceEntries({ ...noBenchmarkRunThroughput, promptTokens: 123, generationTokensPerSecond: 88 });

		expect(entries.map((entry) => entry.key)).toEqual([
			"throughput.ttftMs",
			"throughput.promptTokens",
			"throughput.promptTokensPerSecond",
			"throughput.generationTokens",
			"throughput.generationTokensPerSecond",
			"throughput.cachedPromptTokens",
			"throughput.segmentCount",
		]);
		expect(entries.find((entry) => entry.key === "throughput.promptTokens")?.value).toBe(123);
	});
});

// Repeats exist to answer "how much does this number move between launches", which one reading cannot. The spread is
// computed over the runs already in hand, and WHICH runs count is the whole correctness question.
describe("benchmarkRepeatStats", () => {
	const measured = (id: string, tokensPerSecond: number, overrides = {}) =>
		benchmarkRunSummaryFixture({
			id,
			tokensPerSecond,
			throughput: { ...benchmarkRunSummaryFixture().throughput, generationTokensPerSecond: tokensPerSecond },
			primaryModelName: "owner/Repo:Q4_K_M",
			primaryLaunch: {
				...benchmarkRunSummaryFixture().primaryLaunch,
				kvCacheType: "q8_0",
				effectiveLaunchIdentity: "identity-a",
			},
			...overrides,
		});

	it("keeps two agent variants of one model in different cohorts", () => {
		const terse = (id: string, tokensPerSecond: number) => measured(id, tokensPerSecond, { agentDefinitionId: "agent-2" });

		const stats = benchmarkRepeatStats([measured("a", 80), measured("b", 82), terse("c", 40), terse("d", 42)]);

		expect(stats.size).toBe(2);
		expect(stats.get(benchmarkRepeatCohortKey(measured("a", 80)))?.generationTokensPerSecond?.mean).toBe(81);
		expect(stats.get(benchmarkRepeatCohortKey(terse("c", 40)))?.generationTokensPerSecond?.mean).toBe(41);
	});

	it("averages a cohort and reports its sample spread", () => {
		const stats = benchmarkRepeatStats([measured("a", 80), measured("b", 82), measured("c", 84)]);

		const cohort = stats.get(benchmarkRepeatCohortKey(measured("a", 80)));
		expect(cohort?.generationTokensPerSecond?.count).toBe(3);
		expect(cohort?.generationTokensPerSecond?.mean).toBe(82);
		// Sample (n-1) deviation of 80/82/84 is exactly 2.
		expect(cohort?.generationTokensPerSecond?.stdDev).toBe(2);
		expect(formatStatSummary(cohort?.generationTokensPerSecond ?? null)).toBe("82.0 ± 2.0 (n=3)");
	});

	// A warm-up is the first-launch cost the repeats after it were meant NOT to pay; averaging it in would report the
	// spread of the very thing it controls for. A failed run has no measurement to average at all.
	it("counts only succeeded, non-warm-up runs", () => {
		const stats = benchmarkRepeatStats([
			measured("warm", 20, { isWarmup: true, repeatIndex: 0 }),
			measured("failed", 20, { primaryStatus: "Failed" }),
			measured("a", 80),
			measured("b", 82),
		]);

		expect(stats.get(benchmarkRepeatCohortKey(measured("a", 80)))?.generationTokensPerSecond?.count).toBe(2);
		expect(stats.get(benchmarkRepeatCohortKey(measured("a", 80)))?.generationTokensPerSecond?.mean).toBe(81);
	});

	// The budget is per request, so a sweep's runs match on every launch fact; pooling them would report a spread that
	// is really the budget.
	it("keeps two budgets of one otherwise identical run in different cohorts", () => {
		const low = measured("a", 80, { reasoningBudgetTokens: 256 });
		const high = measured("b", 40, { reasoningBudgetTokens: 4096 });

		const stats = benchmarkRepeatStats([low, high]);

		expect(stats.get(benchmarkRepeatCohortKey(low))?.generationTokensPerSecond?.count).toBe(1);
		expect(stats.get(benchmarkRepeatCohortKey(high))?.generationTokensPerSecond?.count).toBe(1);
	});

	// Two runs of one model on different launch arguments are two experiments; averaging them would report a spread
	// that is really a configuration difference.
	it("keeps different KV types and different launch identities in different cohorts", () => {
		const stats = benchmarkRepeatStats([
			measured("a", 80),
			measured("b", 40, {
				primaryLaunch: {
					...benchmarkRunSummaryFixture().primaryLaunch,
					kvCacheType: "f16",
					effectiveLaunchIdentity: "identity-a",
				},
			}),
			measured("c", 60, {
				primaryLaunch: {
					...benchmarkRunSummaryFixture().primaryLaunch,
					kvCacheType: "q8_0",
					effectiveLaunchIdentity: "identity-b",
				},
			}),
		]);

		expect(stats.size).toBe(3);
	});

	// A model deleted and reinstalled, or a repo tag repointed at new weights, keeps its NAME and changes its content
	// fingerprint. Merging the two builds into one mean would report a spread that is really different weights.
	it("keeps two builds of one model name in different cohorts", () => {
		const rebuilt = measured("c", 40, { modelContentFingerprint: "v1:rebuilt" });
		const stats = benchmarkRepeatStats([measured("a", 80), measured("b", 82), rebuilt]);

		expect(stats.size).toBe(2);
		expect(stats.get(benchmarkRepeatCohortKey(measured("a", 80)))?.generationTokensPerSecond?.count).toBe(2);
		expect(stats.get(benchmarkRepeatCohortKey(rebuilt))?.generationTokensPerSecond?.mean).toBe(40);
	});

	// Without native decode timings the node stores all tokens over the whole run, prefill included. Averaging that into
	// a decode spread would report a speed the model never decoded at.
	it("leaves a run without native decode timings out of the decode spread", () => {
		const blended = measured("blended", 20, {
			throughput: { ...benchmarkRunSummaryFixture().throughput, generationTokensPerSecond: null },
		});

		const stats = benchmarkRepeatStats([measured("a", 80), measured("b", 82), blended]);

		expect(stats.get(benchmarkRepeatCohortKey(blended))?.generationTokensPerSecond).toMatchObject({ count: 2, mean: 81 });
	});

	// "± 0 (n=1)" would state a certainty a single reading does not have, so a lone run renders nothing.
	it("reports no spread below two samples", () => {
		const stats = benchmarkRepeatStats([measured("a", 80)]);

		expect(
			formatStatSummary(stats.get(benchmarkRepeatCohortKey(measured("a", 80)))?.generationTokensPerSecond ?? null),
		).toBeNull();
		expect(formatStatSummary(null)).toBeNull();
	});
});

describe("repeat cohorts across modes", () => {
	// A throughput group is deterministic and its spread is the machine; an answer-variance group samples and its
	// spread is the model. Averaging them would report one number describing neither — and the runs are identical in
	// every other member of the key, so nothing else would have kept them apart.
	const sampled = (id: string, repeatMode: BenchmarkRunSummary["repeatMode"], tokensPerSecond: number) =>
		benchmarkRunSummaryFixture({
			id,
			repeatMode,
			tokensPerSecond,
			throughput: { ...benchmarkRunSummaryFixture().throughput, generationTokensPerSecond: tokensPerSecond },
			repeatIndex: 1,
		});

	it("never averages a sampled group together with a deterministic one", () => {
		const runs = [
			sampled("t1", "Throughput", 100),
			sampled("t2", "Throughput", 102),
			sampled("v1", "AnswerVariance", 40),
			sampled("v2", "AnswerVariance", 42),
		];

		const stats = benchmarkRepeatStats(runs);

		expect(stats.size).toBe(2);
		expect(stats.get(benchmarkRepeatCohortKey(runs[0] as BenchmarkRunSummary))?.generationTokensPerSecond?.mean).toBe(101);
		expect(stats.get(benchmarkRepeatCohortKey(runs[2] as BenchmarkRunSummary))?.generationTokensPerSecond?.mean).toBe(41);
	});

	it("keeps the mode in the cohort key", () => {
		const throughput = sampled("a", "Throughput", 10);
		const variance = sampled("b", "AnswerVariance", 10);

		expect(benchmarkRepeatCohortKey(throughput)).not.toBe(benchmarkRepeatCohortKey(variance));
	});
	// A freeze emits one run per leaf item even for one repeat; two prompts, two temperatures or two agent revisions are
	// different experiments, and a spread over them describes the difference, not the repeats.
	it("keeps the task item, its revision, the temperature and the agent version in the cohort key", () => {
		const base = benchmarkRunSummaryFixture({ taskItemId: "item-1", taskInputHash: "sha256:aaaa", samplingTemperature: 0.2 });
		const key = benchmarkRepeatCohortKey(base);
		const repeat: BenchmarkRunSummary = { ...base, id: "repeat", repeatIndex: 2 };

		expect(benchmarkRepeatCohortKey(repeat)).toBe(key);
		expect(benchmarkRepeatCohortKey({ ...base, taskItemId: "item-2" })).not.toBe(key);
		expect(benchmarkRepeatCohortKey({ ...base, taskInputHash: "sha256:bbbb" })).not.toBe(key);
		expect(benchmarkRepeatCohortKey({ ...base, samplingTemperature: 1 })).not.toBe(key);
		expect(benchmarkRepeatCohortKey({ ...base, agentVersion: 2 })).not.toBe(key);
	});

	it("reports a spread per item, never across a suite's prompts", () => {
		const item = (id: string, taskItemId: string, tokensPerSecond: number) => ({
			...sampled(id, "Throughput", tokensPerSecond),
			taskItemId,
		});

		const stats = benchmarkRepeatStats([item("short", "item-1", 100), item("long", "item-2", 40)]);

		expect([...stats.values()].map((cohort) => cohort.generationTokensPerSecond?.count)).toEqual([1, 1]);
	});

	// The configuration is what a per-configuration aggregate pools: every item, but nothing else.
	it("pools items, and only items, under one configuration", () => {
		const base = benchmarkRunSummaryFixture({ taskItemId: "item-1", samplingTemperature: 0.2 });

		const otherItem: BenchmarkRunSummary = { ...base, taskItemId: "item-2", taskInputHash: "sha256:bbbb" };

		expect(benchmarkConfigurationKey(otherItem)).toBe(benchmarkConfigurationKey(base));
		expect(benchmarkConfigurationKey({ ...base, samplingTemperature: 1 })).not.toBe(benchmarkConfigurationKey(base));
	});

	// Same agent id and version, different tools offered: a freeze before and after the routing fix. A legacy run's
	// unknown offer is its own value, never pooled with a known one.
	it("separates configurations and repeat cohorts by the frozen tool offer, legacy included", () => {
		const offered = benchmarkRunSummaryFixture({ taskItemId: "item-1", toolOfferDigest: "aaaaaaaa1111" });
		const reduced: BenchmarkRunSummary = { ...offered, id: "reduced", toolOfferDigest: "bbbbbbbb2222" };
		const legacy: BenchmarkRunSummary = { ...offered, id: "legacy", toolOfferDigest: null };

		const again: BenchmarkRunSummary = { ...offered, id: "again" };

		expect(benchmarkConfigurationKey(again)).toBe(benchmarkConfigurationKey(offered));
		for (const other of [reduced, legacy]) {
			expect(benchmarkConfigurationKey(other)).not.toBe(benchmarkConfigurationKey(offered));
			expect(benchmarkRepeatCohortKey(other)).not.toBe(benchmarkRepeatCohortKey(offered));
		}
	});
});

describe("benchmarkHeadlineSpeed", () => {
	it("reads decode from the runtime's own timings", () => {
		const run = benchmarkRunSummaryFixture({ tokensPerSecond: 24 });

		expect(benchmarkHeadlineSpeed(run)).toEqual({ value: 24, endToEnd: false });
	});

	// The stored figure falls back to total tokens over the run's duration; it is shown, but never as decode.
	it("marks the stored figure end-to-end when the runtime timed no decode", () => {
		const run = benchmarkRunSummaryFixture({
			tokensPerSecond: 18,
			throughput: { ...benchmarkRunSummaryFixture().throughput, generationTokensPerSecond: null },
		});

		expect(benchmarkHeadlineSpeed(run)).toEqual({ value: 18, endToEnd: true });
	});

	it("marks nothing when no speed was measured at all", () => {
		const run = benchmarkRunSummaryFixture({
			tokensPerSecond: null,
			throughput: { ...benchmarkRunSummaryFixture().throughput, generationTokensPerSecond: null },
		});

		expect(benchmarkHeadlineSpeed(run)).toEqual({ value: null, endToEnd: false });
	});
});
