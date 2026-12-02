import { BarChart, ScatterChart } from "@mantine/charts";
import { Button, ColorSwatch, Group, Stack, Text } from "@mantine/core";
import { useMemo } from "react";
import { useTranslation } from "react-i18next";

import { EmptyState } from "@/core/ui/components/EmptyState/EmptyState";
import { SectionCard } from "@/core/ui/components/SectionCard/SectionCard";
import { BenchmarkRunsTornNote } from "@/features/benchmarks/components/BenchmarkRunsTornNote";
import {
	fidelityBarSeries,
	hasChartableRuns,
	reasoningBudgetSeries,
	speedBarSeries,
	throughputScatterSeries,
} from "@/features/benchmarks/models/BenchmarkChartData";
import type { BenchmarkRunSummary } from "@/features/benchmarks/models/BenchmarkModels";
import { formatStatSummary } from "@/features/benchmarks/models/BenchmarkThroughput";

// Built on `@mantine/charts` — the app's existing charting layer (the usage dashboard is the other user), which is
// recharts underneath. Reusing it rather than driving recharts directly buys the theme-aware frame, tooltip and legend
// this surface would otherwise hand-roll, and keeps one charting convention in the client instead of two.
//
// Every axis here is DISPLAY ONLY. Throughput, perplexity and KL divergence never enter `rank`, and no panel orders
// anything by them.

/**
 * The categorical order, fixed and never cycled: a seventh series is left out rather than repainted as the first,
 * because two series sharing a color is a chart that lies about identity.
 *
 * Each slot names its light and dark value through CSS `light-dark()` rather than a Mantine shade token, because a
 * shade token resolves to ONE hex in both schemes. The two rows are validated independently against their own surface
 * — same hue, different step — for lightness band, chroma, color-vision separation and contrast. The light row
 * carries a sub-3:1 contrast note on its warm and green slots, discharged by the relief this surface already has:
 * every series is named in the legend, every point is labeled in its tooltip, and the runs table above is the same
 * numbers as text.
 */
const seriesColors = [
	"light-dark(#228be6, #339af0)",
	"light-dark(#fd7e14, #e8590c)",
	"light-dark(#12b886, #0ca678)",
	"light-dark(#be4bdb, #cc5de8)",
	"light-dark(#82c91e, #66a80f)",
	"light-dark(#e64980, #e64980)",
] as const;

const chartHeight = 240;
const oneDecimal = (value: number): string => value.toFixed(1);

/**
 * A scatter series is NAMED by a letter, never by its label: the chart library's legend splits a series name on dots and
 * keeps the last segment, so `alpha.gguf` and `beta.gguf` would both read `gguf`. The label is rendered here instead,
 * as plain text beside the plot, and the letter is what the chart's own tooltip and announcer say.
 */
const seriesKey = (index: number): string => String.fromCharCode(65 + index);

function CohortLegend({ labels, testId }: { labels: readonly string[]; testId: string }) {
	return (
		<Stack component="ul" gap={2} m={0} p={0} style={{ listStyle: "none" }} data-testid={testId}>
			{labels.map((label, index) => (
				<Group component="li" key={seriesKey(index)} gap={6} wrap="nowrap">
					<ColorSwatch color={seriesColors[index] as string} size={10} withShadow={false} aria-hidden={true} />
					<Text size="xs">{`${seriesKey(index)} · ${label}`}</Text>
				</Group>
			))}
		</Stack>
	);
}

/** The tooltip names a point by its series letter; this restores the cohort label beside it. */
const tooltipLabel =
	(labels: readonly string[]) =>
	(_label: unknown, payload: readonly { payload?: { name?: string } }[]): string => {
		const key = payload[0]?.payload?.name ?? "";
		const label = labels[key.charCodeAt(0) - 65];
		return label === undefined ? key : `${key} · ${label}`;
	};

/** Panel wrapper: one title, one optional note, one plot. */
function ChartPanel({ title, note, children }: { title: string; note?: string; children: React.ReactNode }) {
	return (
		<Stack gap={4}>
			<Text size="sm" fw={600}>
				{title}
			</Text>
			{note === undefined ? null : (
				<Text size="xs" c="dimmed">
					{note}
				</Text>
			)}
			{children}
		</Stack>
	);
}

/**
 * Every measured repeat as its own point, one series per repeat cohort — one task item under one configuration (model
 * build, KV type, launch identity, agent version, repeat mode, temperature, budget). Cohorts rather than models, because
 * two runs of one model on different launch arguments are two different experiments and one cloud over both would show
 * a spread that is really a configuration difference.
 * Decode only: a run whose runtime timed no decode stores an end-to-end figure, and it is left off this axis.
 */
function ThroughputScatter({ runs }: { runs: readonly BenchmarkRunSummary[] }) {
	const { t } = useTranslation();
	const series = useMemo(() => throughputScatterSeries(runs, t), [runs, t]);
	if (series.length === 0) {
		return null;
	}
	const shown = series.slice(0, seriesColors.length);
	const hidden = series.length - shown.length;
	// The cohort's mean and sigma ride in the legend rather than as a second mark: they are one fact about the cloud,
	// and drawing them would double the marks for a number the label already states.
	const labels = shown.map((cohort) => {
		const stats = formatStatSummary(cohort.stats);
		return stats === null ? cohort.label : `${cohort.label} — ${stats}`;
	});
	return (
		<ChartPanel
			title={t("pages.benchmarks.charts.throughputTitle", "Decode speed per repeat")}
			note={
				hidden > 0
					? t("pages.benchmarks.charts.cohortsHidden", "Showing {{shown}} of {{total}} repeat cohorts.", {
							shown: shown.length,
							total: series.length,
						})
					: undefined
			}
		>
			<ScatterChart
				h={chartHeight}
				data={shown.map((cohort, index) => ({
					name: seriesKey(index),
					color: seriesColors[index] as string,
					data: cohort.points.map((point) => ({
						repeat: point.repeat,
						generationTokensPerSecond: point.generationTokensPerSecond,
					})),
				}))}
				dataKey={{ x: "repeat", y: "generationTokensPerSecond" }}
				labels={{
					x: t("pages.benchmarks.charts.repeatAxis", "Repeat"),
					y: t("pages.benchmarks.metrics.speed", "tok/s"),
				}}
				xAxisProps={{ allowDecimals: false }}
				tooltipProps={{ labelFormatter: tooltipLabel(labels) }}
				data-testid="benchmark-chart-throughput"
			/>
			<CohortLegend labels={labels} testId="benchmark-chart-throughput-legend" />
		</ChartPanel>
	);
}

/**
 * Prefill and decode side by side, one bar group per repeat cohort. Time to first token is a SEPARATE panel rather than a third bar here: it is
 * milliseconds against tokens per second, and two scales on one axis makes every comparison drawn on it meaningless.
 */
function SpeedBars({ runs }: { runs: readonly BenchmarkRunSummary[] }) {
	const { t } = useTranslation();
	const bars = useMemo(() => speedBarSeries(runs, t), [runs, t]);
	if (bars.length === 0) {
		return null;
	}
	return (
		<>
			<ChartPanel
				title={t("pages.benchmarks.charts.speedTitle", "Prefill and decode speed per configuration")}
				note={t(
					"pages.benchmarks.charts.speedNote",
					"Mean over every measured run of a configuration, across its task items. Not a repeat spread.",
				)}
			>
				<BarChart
					h={chartHeight}
					data={[...bars]}
					dataKey="label"
					unit=" tok/s"
					valueFormatter={oneDecimal}
					series={[
						{
							name: "promptTokensPerSecond",
							label: t("pages.benchmarks.metrics.pp", "Prompt processing (pp)"),
							color: seriesColors[0],
						},
						{
							name: "generationTokensPerSecond",
							label: t("pages.benchmarks.metrics.tg", "Generation (tg)"),
							color: seriesColors[1],
						},
					]}
					withLegend={true}
					data-testid="benchmark-chart-speed"
				/>
			</ChartPanel>
			{/* One series, so no legend box: the title names it. */}
			<ChartPanel
				title={t("pages.benchmarks.charts.ttftTitle", "Time to first token per configuration")}
				note={t(
					"pages.benchmarks.charts.speedNote",
					"Mean over every measured run of a configuration, across its task items. Not a repeat spread.",
				)}
			>
				<BarChart
					h={chartHeight}
					data={[...bars]}
					dataKey="label"
					unit=" ms"
					valueFormatter={(value) => String(Math.round(value))}
					series={[{ name: "ttftMs", label: t("pages.benchmarks.metrics.ttft", "Time to first token"), color: seriesColors[2] }]}
					data-testid="benchmark-chart-ttft"
				/>
			</ChartPanel>
		</>
	);
}

/**
 * One panel per model group: its quants against each other on perplexity, which is the comparison the fidelity axis
 * exists to make. KL divergence gets its own panel when the project measured it — it lives near zero while perplexity
 * lives near seven, and one axis cannot carry both honestly.
 */
function FidelityBars({ runs }: { runs: readonly BenchmarkRunSummary[] }) {
	const { t } = useTranslation();
	const groups = useMemo(() => fidelityBarSeries(runs, t), [runs, t]);
	const displayOnly = t("pages.benchmarks.fidelity.displayOnly", "Display only — fidelity never ranks a run.");
	if (groups.length === 0) {
		return null;
	}
	return (
		<>
			{groups.map((group) => (
				<ChartPanel
					key={group.key}
					title={t("pages.benchmarks.charts.perplexityTitle", "Perplexity per quant — {{model}}", { model: group.label })}
					note={`${group.measurement} ${displayOnly}`}
				>
					<BarChart
						h={chartHeight}
						data={[...group.bars]}
						dataKey="quant"
						// Perplexity differences between quants are fractions of a point on a value near seven, so a
						// zero-based axis would render every bar at visually the same height.
						yAxisProps={{ domain: ["auto", "auto"] }}
						valueFormatter={(value) => value.toFixed(4)}
						series={[
							{
								name: "perplexityMean",
								label: t("pages.benchmarks.charts.perplexity", "Perplexity"),
								color: seriesColors[3],
							},
						]}
						data-testid="benchmark-chart-perplexity"
					/>
				</ChartPanel>
			))}
			{groups
				.filter((group) => group.bars.some((bar) => bar.kldMean !== null))
				.map((group) => (
					<ChartPanel
						key={`${group.key}-kld`}
						title={t("pages.benchmarks.charts.kldTitle", "KL divergence per quant — {{model}}", { model: group.label })}
						note={`${group.measurement} ${displayOnly}`}
					>
						<BarChart
							h={chartHeight}
							data={[...group.bars]}
							dataKey="quant"
							valueFormatter={(value) => value.toFixed(4)}
							series={[{ name: "kldMean", label: t("pages.benchmarks.charts.kld", "KL divergence"), color: seriesColors[4] }]}
							data-testid="benchmark-chart-kld"
						/>
					</ChartPanel>
				))}
		</>
	);
}

/**
 * Quality against the reasoning budget the run was frozen with, one series per cohort (the budget left out, since it is
 * the axis), so two models or two KV types are two clouds rather than one line zig-zagging between them. Rendered only
 * for a cohort whose budget actually varies — with one budget it is a vertical stack of points that answers nothing.
 */
function ReasoningBudgetPanel({ runs }: { runs: readonly BenchmarkRunSummary[] }) {
	const { t } = useTranslation();
	const series = useMemo(() => reasoningBudgetSeries(runs, t), [runs, t]);
	if (series.length === 0) {
		return null;
	}
	const shown = series.slice(0, seriesColors.length);
	return (
		<ChartPanel
			title={t("pages.benchmarks.charts.reasoningBudgetTitle", "Quality against the frozen reasoning budget")}
			note={
				series.length > shown.length
					? t("pages.benchmarks.charts.cohortsHidden", "Showing {{shown}} of {{total}} repeat cohorts.", {
							shown: shown.length,
							total: series.length,
						})
					: t("pages.benchmarks.charts.reasoningBudgetNote", "Across the measured runs listed above.")
			}
		>
			<ScatterChart
				h={chartHeight}
				data={shown.map((cohort, index) => ({
					name: seriesKey(index),
					color: seriesColors[index] as string,
					data: cohort.points.map((point) => ({
						reasoningBudgetTokens: point.reasoningBudgetTokens,
						qualityScore: point.qualityScore,
					})),
				}))}
				dataKey={{ x: "reasoningBudgetTokens", y: "qualityScore" }}
				labels={{
					x: t("pages.benchmarks.charts.budgetAxis", "Thinking budget (tokens)"),
					y: t("pages.benchmarks.rank.quality", "Quality"),
				}}
				yAxisProps={{ domain: [0, 100] }}
				tooltipProps={{ labelFormatter: tooltipLabel(shown.map((cohort) => cohort.label)) }}
				data-testid="benchmark-chart-reasoning-budget"
			/>
			<CohortLegend labels={shown.map((cohort) => cohort.label)} testId="benchmark-chart-reasoning-budget-legend" />
		</ChartPanel>
	);
}

/**
 * The benchmark charts. Lazily mounted so the route's first paint does not pay for the charting library, and every
 * panel hides itself when its data does not exist — a project with one model and no fidelity measurement renders the
 * empty state rather than four axes with nothing on them.
 */
export default function BenchmarkCharts({
	runs,
	totalCount,
	isLoadingMore = false,
	onLoadMore,
	onReload,
}: {
	runs: readonly BenchmarkRunSummary[];
	/** Runs the project has in total; more than `runs.length` means the charts are drawn from the loaded pages only. */
	totalCount?: number;
	isLoadingMore?: boolean;
	/** Loads the next page of runs. Offered here because a suite's combinations view hides the run list and its pager. */
	onLoadMore?: () => void;
	/** Offered only while the loaded pages disagree (offset paging tore them); the coverage note then always shows. */
	onReload?: () => void;
}) {
	const { t } = useTranslation();
	// Every panel and every spread is computed client-side over the loaded pages, so n and the means move as pages load.
	// Saying so is the whole fix: fetching every page here would be unbounded for a large project. Shown on the empty
	// branch too, since older measured runs may sit on a page not loaded yet.
	const partial =
		onReload !== undefined || (totalCount !== undefined && totalCount > runs.length) ? (
			<Group gap="sm">
				<Text size="sm" c="dimmed" data-testid="benchmark-charts-partial">
					{t("pages.benchmarks.charts.partial", "These charts cover the {{loaded}} loaded runs of {{total}}.", {
						loaded: runs.length,
						total: totalCount ?? runs.length,
					})}
				</Text>
				{onReload === undefined ? null : <BenchmarkRunsTornNote onReload={onReload} />}
				{onLoadMore === undefined ? null : (
					<Button
						variant="subtle"
						size="xs"
						loading={isLoadingMore}
						onClick={() => onLoadMore()}
						data-testid="benchmark-charts-load-more"
					>
						{t("pages.benchmarks.rank.loadMore", "Load more")}
					</Button>
				)}
			</Group>
		) : null;
	// `titleOrder={3}` on both branches: this card is mounted INSIDE the "Runs" SectionCard, so its heading is a
	// subsection of that section rather than another top-level one. It is the only nested SectionCard in the app.
	// Every panel draws from the same plottable set, so one check answers "is this section empty" rather than four
	// series being recomputed to find out.
	if (!hasChartableRuns(runs)) {
		return (
			<SectionCard title={t("pages.benchmarks.charts.title", "Charts")} titleOrder={3} data-testid="benchmark-charts">
				<Stack gap="sm">
					{partial}
					<EmptyState message={t("pages.benchmarks.charts.empty", "No measured runs to chart yet.")} size="sm" />
				</Stack>
			</SectionCard>
		);
	}

	return (
		<SectionCard title={t("pages.benchmarks.charts.title", "Charts")} titleOrder={3} data-testid="benchmark-charts">
			<Stack gap="lg">
				{partial}
				<ThroughputScatter runs={runs} />
				<SpeedBars runs={runs} />
				<FidelityBars runs={runs} />
				<ReasoningBudgetPanel runs={runs} />
			</Stack>
		</SectionCard>
	);
}
