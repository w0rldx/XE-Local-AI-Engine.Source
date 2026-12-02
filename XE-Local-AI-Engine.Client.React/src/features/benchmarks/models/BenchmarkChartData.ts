import type { TFunction } from "i18next";

import { benchmarkCellBudgetLabel } from "@/features/benchmarks/models/BenchmarkCells";
import { isKldComparable } from "@/features/benchmarks/models/BenchmarkFidelity";
import type { BenchmarkRunFidelity, BenchmarkRunSummary } from "@/features/benchmarks/models/BenchmarkModels";
import { benchmarkBaseModelLabel, benchmarkQuantTag } from "@/features/benchmarks/models/BenchmarkModels";
import type { BenchmarkStatSummary } from "@/features/benchmarks/models/BenchmarkThroughput";
import {
	benchmarkConfigurationKey,
	benchmarkLaunchCohortKey,
	benchmarkRepeatCohortKey,
	benchmarkRepeatStats,
} from "@/features/benchmarks/models/BenchmarkThroughput";

// Pure shaping for the charts. Kept out of the chart component so the rules that decide WHICH runs a point may be
// computed from are testable without rendering anything — and so a chart library swap costs no arithmetic.
//
// One rule runs through all of it: a warm-up and a non-succeeded run are excluded everywhere. A warm-up is the
// first-launch cost the repeats after it were meant not to pay, so plotting it would show the spread of the thing
// being controlled for; a failed run has no measurement at all, and 0 is a measurement.

const isPlottable = (run: BenchmarkRunSummary): boolean => run.primaryStatus === "Succeeded" && !run.isWarmup;
const finite = (value: number | null | undefined): value is number =>
	value !== null && value !== undefined && Number.isFinite(value);

/**
 * Whether anything at all can be charted. Every panel derives from the same set of plottable runs, so one check
 * answers "is this section empty" without recomputing four series to find out.
 */
export const hasChartableRuns = (runs: readonly BenchmarkRunSummary[]): boolean => runs.some(isPlottable);

/** The row label for a run: the base model with its quant tag, which is what distinguishes a group's rows. */
export function benchmarkRunLabel(run: BenchmarkRunSummary): string {
	const quant = benchmarkQuantTag(run.primaryModelName);
	return quant === "" ? run.primaryModelName : `${benchmarkBaseModelLabel(run.primaryModelName)} ${quant}`;
}

function groupRuns<T>(runs: readonly T[], keyOf: (run: T) => string) {
	const groups = new Map<string, T[]>();
	for (const run of runs) {
		const key = keyOf(run);
		const bucket = groups.get(key);
		if (bucket) {
			bucket.push(run);
		} else {
			groups.set(key, [run]);
		}
	}
	return groups;
}

type CohortFacet = (run: BenchmarkRunSummary, t: TFunction) => string;
/** The first 8 characters past a `scheme:` prefix — enough to tell two ids apart in a caption. */
const shortId = (value: string): string => value.slice(value.indexOf(":") + 1).slice(0, 8);
const kvFacet: CohortFacet = (run) => run.primaryLaunch.kvCacheType ?? "";
const launchFacet: CohortFacet = (run, t) => {
	const identity = run.primaryLaunch.effectiveLaunchIdentity ?? run.primaryLaunch.intendedLaunchIdentity;
	return identity === null ? "" : t("pages.benchmarks.charts.launchFacet", "launch {{id}}", { id: identity.slice(0, 8) });
};
const buildFacet: CohortFacet = (run, t) =>
	t("pages.benchmarks.charts.buildFacet", "build {{id}}", { id: shortId(run.modelContentFingerprint) });
const temperatureFacet: CohortFacet = (run, t) =>
	run.samplingTemperature === null
		? ""
		: t("pages.benchmarks.charts.temperatureFacet", "temperature {{value}}", { value: run.samplingTemperature });
const itemFacet: CohortFacet = (run, t) =>
	run.taskItemIndex === null ? "" : t("pages.benchmarks.charts.itemFacet", "item {{index}}", { index: run.taskItemIndex + 1 });
// Last resorts, reached only when every readable facet still collides: duplicate agent names at one version, or two
// revisions of one item.
const agentIdFacet: CohortFacet = (run, t) =>
	t("pages.benchmarks.charts.agentIdFacet", "agent {{id}}", { id: shortId(run.agentDefinitionId) });
// A legacy run's unknown offer stays blank; beside a known offer's facet that still tells the two apart.
const toolsFacet: CohortFacet = (run, t) =>
	run.toolOfferDigest === null
		? ""
		: t("pages.benchmarks.charts.toolsFacet", "tools {{id}}", { id: shortId(run.toolOfferDigest) });
const itemRevisionFacet: CohortFacet = (run, t) =>
	run.taskInputHash === null
		? ""
		: t("pages.benchmarks.charts.itemRevisionFacet", "rev {{id}}", { id: shortId(run.taskInputHash) });
/** What a fidelity measurement depends on: the members of {@link benchmarkLaunchCohortKey} beyond the name. */
const launchFacets: readonly CohortFacet[] = [kvFacet, launchFacet, buildFacet];
/** Every member of {@link benchmarkConfigurationKey} beyond the name, in the order an operator reads them. */
const configurationFacets: readonly CohortFacet[] = [
	kvFacet,
	(run) => `${run.agentName} v${run.agentVersion}`,
	(run, t) => t(`pages.benchmarks.run.repeatModes.${run.repeatMode}`, run.repeatMode),
	temperatureFacet,
	(run, t) => benchmarkCellBudgetLabel(run, t),
	launchFacet,
	buildFacet,
	agentIdFacet,
	toolsFacet,
];
/** Every member of {@link benchmarkRepeatCohortKey}: the configuration's facets plus the task item. */
const cohortFacets: readonly CohortFacet[] = [itemFacet, ...configurationFacets, itemRevisionFacet];

/**
 * One name per cohort, from one sample run of each. A facet is appended only where it tells a cohort from another that
 * would otherwise share its name, so a chart of one KV type per model reads `model Q4_K_M` and two KV types of one
 * model read `model Q4_K_M · q8_0` and `model Q4_K_M · f16`.
 *
 * Linear per facet: each caption's facet values are indexed once, so a thousand distinct captions cost a thousand
 * lookups rather than a million comparisons. Samples are one per distinct cohort key, so a caption still shared once
 * every facet is spent (an id prefix collision, or an item deleted and recreated at the same index under a new id)
 * gets an ordinal: two cohorts never read the same. The ordinals follow the cohort keys (`keys`, one per sample), not
 * the samples' order, so a newer run never swaps the captions of two cohorts the chart already showed.
 */
function cohortLabels(
	samples: readonly BenchmarkRunSummary[],
	keys: readonly string[],
	t: TFunction,
	base: (run: BenchmarkRunSummary) => string = benchmarkRunLabel,
	facets: readonly CohortFacet[] = cohortFacets,
): string[] {
	let labels = samples.map(base);
	for (const facet of facets) {
		const values = samples.map((run) => facet(run, t));
		const valuesByLabel = new Map<string, Set<string>>();
		labels.forEach((label, index) => {
			const seen = valuesByLabel.get(label);
			if (seen) {
				seen.add(values[index] as string);
			} else {
				valuesByLabel.set(label, new Set([values[index] as string]));
			}
		});
		// A label differs from another of the same caption exactly when that caption carries more than one value here.
		labels = labels.map((label, index) => {
			const value = values[index] as string;
			return value !== "" && (valuesByLabel.get(label)?.size ?? 0) > 1 ? `${label} · ${value}` : label;
		});
	}
	const shared = groupRuns(
		labels.map((label, index) => ({ label, index })),
		(entry) => entry.label,
	);
	for (const entries of shared.values()) {
		if (entries.length > 1) {
			const byKey = entries.toSorted((left, right) => ((keys[left.index] as string) < (keys[right.index] as string) ? -1 : 1));
			byKey.forEach(({ label, index }, ordinal) => {
				labels[index] = `${label} · #${ordinal + 1}`;
			});
		}
	}
	return labels;
}

/** One measured repeat, as a scatter point. `repeat` is the node's own index, so a group reads left to right in order. */
export interface BenchmarkThroughputPoint {
	runId: string;
	label: string;
	repeat: number;
	/** Decode (tg) from the runtime's own timings; a run without them is not a point on a decode axis. */
	generationTokensPerSecond: number;
}

/**
 * One repeat cohort — one task item answered under one configuration ({@link benchmarkRepeatCohortKey}) — with its
 * measured points and the mean/σ over them. Cohorts rather than models, because two runs of one model on different launch arguments are
 * two different experiments and a spread computed across them would really be a configuration difference.
 */
export interface BenchmarkThroughputSeries {
	key: string;
	label: string;
	points: BenchmarkThroughputPoint[];
	/**
	 * Mean and sample deviation over the cohort's points, or null when it reported none. A one-sample summary is kept
	 * rather than nulled — the caller renders it through `formatStatSummary`, which is where "± 0 (n=1)" is refused,
	 * because that is a display rule and this is the measurement.
	 */
	stats: BenchmarkStatSummary | null;
}

export function throughputScatterSeries(runs: readonly BenchmarkRunSummary[], t: TFunction): BenchmarkThroughputSeries[] {
	const stats = benchmarkRepeatStats(runs);
	const cohorts = groupRuns(
		runs.filter((run) => isPlottable(run) && finite(run.throughput.generationTokensPerSecond)),
		benchmarkRepeatCohortKey,
	);
	const labels = cohortLabels(
		[...cohorts.values()].map((cohort) => cohort[0] as BenchmarkRunSummary),
		[...cohorts.keys()],
		t,
	);
	return [...cohorts].map(([key, cohort], index) => ({
		key,
		label: labels[index] as string,
		points: cohort
			.map((run) => ({
				runId: run.id,
				label: labels[index] as string,
				// A plain run carries no repeat index; it is the cohort's only point, so 1 places it where a single repeat would be.
				repeat: run.repeatIndex ?? 1,
				generationTokensPerSecond: run.throughput.generationTokensPerSecond as number,
			}))
			.sort((left, right) => left.repeat - right.repeat),
		stats: stats.get(key)?.generationTokensPerSecond ?? null,
	}));
}

/** Prefill, decode and latency of one repeat cohort side by side. Means over its plottable runs; null where none reported it. */
export interface BenchmarkSpeedBar {
	key: string;
	label: string;
	promptTokensPerSecond: number | null;
	/** Decode (tg) from the runtime's own timings only, never the blended fallback a run without them stores. */
	generationTokensPerSecond: number | null;
	ttftMs: number | null;
}

const mean = (values: readonly number[]): number | null =>
	values.length === 0 ? null : values.reduce((total, value) => total + value, 0) / values.length;

/**
 * pp, tg and TTFT per configuration ({@link benchmarkConfigurationKey}): a bar averages every measured run of one
 * configuration ACROSS the suite's task items, so it is a per-configuration aggregate, never a repeat spread. A bar that
 * averaged a model's Q3 and Q8, its two KV types or its two agent variants would report a speed none of them has.
 */
export function speedBarSeries(runs: readonly BenchmarkRunSummary[], t: TFunction): BenchmarkSpeedBar[] {
	const cohorts = groupRuns(runs.filter(isPlottable), benchmarkConfigurationKey);
	const labels = cohortLabels(
		[...cohorts.values()].map((cohort) => cohort[0] as BenchmarkRunSummary),
		[...cohorts.keys()],
		t,
		benchmarkRunLabel,
		configurationFacets,
	);
	return [...cohorts].map(([key, cohort], index) => ({
		key,
		label: labels[index] as string,
		promptTokensPerSecond: mean(cohort.map((run) => run.throughput.promptTokensPerSecond).filter(finite)),
		generationTokensPerSecond: mean(cohort.map((run) => run.throughput.generationTokensPerSecond).filter(finite)),
		ttftMs: mean(cohort.map((run) => run.throughput.ttftMs).filter(finite)),
	}));
}

/**
 * One build's fidelity bar inside its model group. `quant` is the axis name: the quant tag, plus the KV type, launch or
 * build wherever two bars of one group would otherwise share it. `kldMean` is null unless the node called it comparable.
 */
export interface BenchmarkFidelityBar {
	label: string;
	quant: string;
	perplexityMean: number;
	perplexityStdErr: number | null;
	kldMean: number | null;
}

/** A model group's quants, keyed by the base model so the chart can render one panel per model. */
export interface BenchmarkFidelityGroup {
	key: string;
	/** The base model, without any quant tag. */
	label: string;
	/** What the group was measured over (chunks, window, corpus): two panels of one model differ here and only here. */
	measurement: string;
	bars: BenchmarkFidelityBar[];
}

/**
 * Perplexity per quant, grouped by base model — the comparison the axis exists for. Three rules it enforces:
 *
 * - Only runs whose perplexity was measured over the SAME corpus at the SAME window and the SAME chunk count enter one
 *   group. Ten and 200 chunks of one corpus are two amounts of text, so a run measured differently is a separate
 *   group rather than a bar beside numbers it does not compare with.
 * - One bar per launch cohort ({@link benchmarkLaunchCohortKey}), never per quant tag: perplexity replays the run's own
 *   build, KV type and placement, so two builds or two KV types under one tag are two bars, each named apart.
 * - A KLD is plotted only while the node calls it comparable; a stale one contributes null, never a bar. It is picked
 *   apart from the perplexity: a newer perplexity-only run of the cohort never hides an older comparable KLD.
 *
 * A group with one bar is dropped: a single bar answers no comparison, and the panel it would occupy is noise.
 */
export function fidelityBarSeries(runs: readonly BenchmarkRunSummary[], t: TFunction): BenchmarkFidelityGroup[] {
	const measured = runs.filter((run) => isPlottable(run) && finite(run.fidelity?.perplexityMean));
	// The corpus and window are what make two perplexity numbers the same measurement; without both, they are two
	// different questions plotted on one axis.
	const groups = groupRuns(
		measured,
		(run) =>
			`${run.modelGroupKey}|${run.fidelity?.perplexityCorpusId ?? ""}|${run.fidelity?.perplexityContextTokens ?? ""}|${run.fidelity?.perplexityChunks ?? ""}`,
	);
	return [...groups]
		.map(([key, group]) => {
			// One bar per launch cohort: its repeats and agent variants replay the same measurement, so the first stands for them.
			const launchCohorts = groupRuns(group, benchmarkLaunchCohortKey);
			const cohorts = [...launchCohorts.values()];
			const samples = cohorts.map((cohort) => cohort[0] as BenchmarkRunSummary);
			const quants = cohortLabels(
				samples,
				[...launchCohorts.keys()],
				t,
				(run) => benchmarkQuantTag(run.primaryModelName) || run.primaryModelName,
				launchFacets,
			);
			const bars = samples.map((run, index) => {
				const fidelity = run.fidelity as BenchmarkRunFidelity;
				const kld = cohorts[index]
					?.map((member) => member.fidelity as BenchmarkRunFidelity)
					.find((candidate) => isKldComparable(candidate) && finite(candidate.kldMean));
				return {
					label: benchmarkRunLabel(run),
					quant: quants[index] as string,
					perplexityMean: fidelity.perplexityMean as number,
					perplexityStdErr: fidelity.perplexityStdErr,
					kldMean: kld?.kldMean ?? null,
				};
			});
			// Every member shares the corpus, window and chunk count (they are the group key), so the first sample speaks for all.
			const sample = samples[0] as BenchmarkRunSummary;
			const measured = sample.fidelity as BenchmarkRunFidelity;
			return {
				key,
				// From the model NAME: the bar label already carries the first quant's tag, which no colon separates.
				label: benchmarkBaseModelLabel(sample.primaryModelName),
				measurement: t(
					"pages.benchmarks.charts.perplexityMeasurement",
					"Measured over {{chunks}} chunks at a {{window}}-token window ({{corpus}}).",
					{
						chunks: measured.perplexityChunks ?? "—",
						window: measured.perplexityContextTokens ?? "—",
						corpus: measured.perplexityCorpusId ?? "—",
					},
				),
				bars,
			};
		})
		.filter((group) => group.bars.length > 1);
}

/** One run's quality against the reasoning budget it was frozen with. */
export interface BenchmarkReasoningBudgetPoint {
	runId: string;
	reasoningBudgetTokens: number;
	qualityScore: number;
}

/** One cohort's runs across the budgets it was swept over: every member of the repeat cohort, task item included, but the budget. */
export interface BenchmarkReasoningBudgetSeries {
	key: string;
	label: string;
	points: BenchmarkReasoningBudgetPoint[];
}

/**
 * Quality against the frozen reasoning budget, one series per cohort with the budget left out of its key, because the
 * budget is the x axis: two models, KV types, agents or launches are two curves, never one. A series is kept only when
 * its budget actually VARIES: with one budget it is a vertical stack of points that says nothing, and a second budget
 * comes from a launch-time budget sweep, so hiding it is the ordinary case rather than a degraded one.
 */
export function reasoningBudgetSeries(runs: readonly BenchmarkRunSummary[], t: TFunction): BenchmarkReasoningBudgetSeries[] {
	const cohorts = groupRuns(
		runs.filter((run) => isPlottable(run) && finite(run.reasoningBudgetTokens) && finite(run.qualityScore)),
		(run) => benchmarkRepeatCohortKey({ ...run, reasoningBudgetTokens: null }),
	);
	const swept = [...cohorts].filter(([, cohort]) => new Set(cohort.map((run) => run.reasoningBudgetTokens)).size > 1);
	// Each sample's budget is blanked so the budget, which is the axis, never becomes part of a series name.
	const labels = cohortLabels(
		swept.map(([, cohort]) => ({ ...(cohort[0] as BenchmarkRunSummary), reasoningBudgetTokens: null })),
		swept.map(([key]) => key),
		t,
	);
	return swept.map(([key, cohort], index) => ({
		key,
		label: labels[index] as string,
		points: cohort
			.map((run) => ({
				runId: run.id,
				reasoningBudgetTokens: run.reasoningBudgetTokens as number,
				qualityScore: run.qualityScore as number,
			}))
			.sort((left, right) => left.reasoningBudgetTokens - right.reasoningBudgetTokens),
	}));
}
