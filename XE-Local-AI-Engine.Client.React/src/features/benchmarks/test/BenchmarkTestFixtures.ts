import type { BenchmarkCell, BenchmarkCellItem } from "@/features/benchmarks/models/BenchmarkCells";
import type {
	BenchmarkRunDetail,
	BenchmarkRunFidelity,
	BenchmarkRunJudge,
	BenchmarkRunSummary,
} from "@/features/benchmarks/models/BenchmarkModels";
import { noBenchmarkLaunchFacts, noBenchmarkRunJudge } from "@/features/benchmarks/models/BenchmarkModels";
import type { BenchmarkTaskItem } from "@/features/benchmarks/models/BenchmarkTaskItems";

// One neutral run per shape, so a contract change lands in a single fixture instead of in every benchmark suite.
// Deliberately a succeeded, unjudged, unranked run: every test states the facts it is actually about.

export const benchmarkJudgeFixture = (overrides: Partial<BenchmarkRunJudge> = {}): BenchmarkRunJudge => ({
	...noBenchmarkRunJudge,
	...overrides,
});

/** A succeeded perplexity-only measurement: KLD is opt-in, so `none` is the ordinary state, not a degraded one. */
export const benchmarkFidelityFixture = (overrides: Partial<BenchmarkRunFidelity> = {}): BenchmarkRunFidelity => ({
	status: "succeeded",
	attemptId: "attempt-1",
	perplexityMean: 6.7977,
	perplexityStdErr: 0.074_05,
	perplexityChunks: 200,
	perplexityContextTokens: 512,
	perplexityCorpusId: "wikitext2-raw-test@abc123def456",
	kldState: "none",
	kldMean: null,
	kldP99: null,
	topTokenAgreement: null,
	kldBaseFingerprint: null,
	errorMessage: null,
	...overrides,
});

export function benchmarkRunSummaryFixture(overrides: Partial<BenchmarkRunSummary> = {}): BenchmarkRunSummary {
	return {
		id: "run-1",
		projectId: "project-1",
		primaryModelName: "model.gguf",
		primaryModelOrigin: null,
		modelContentFingerprint: "v1:test",
		modelGroupKey: "v1:test",
		repeatGroupId: null,
		repeatIndex: null,
		isWarmup: false,
		repeatMode: "Throughput",
		samplingSeed: null,
		samplingTemperature: null,
		toolOfferDigest: null,
		agentName: "agent",
		agentDefinitionId: "agent-1",
		agentVersion: 1,
		requestedContextTokens: 4096,
		primaryStatus: "Succeeded",
		judge: noBenchmarkRunJudge,
		qualityScore: null,
		qualityScoreSource: "none",
		rank: null,
		rankExclusionReason: null,
		primaryStopReason: "stop",
		effectiveContextTokens: 4096,
		durationMs: 1250,
		totalTokens: 30,
		tokensPerSecond: 24,
		throughput: {
			ttftMs: 180,
			promptTokens: 512,
			promptTokensPerSecond: 640,
			generationTokens: 30,
			generationTokensPerSecond: 24,
			cachedPromptTokens: 0,
			segmentCount: 1,
		},
		fidelity: null,
		userScore: null,
		taskItemId: null,
		taskItemIndex: null,
		taskInputHash: null,
		toolCallCount: null,
		toolTimeMs: null,
		reasoningBudgetTokens: null,
		reasoningTokens: null,
		appliedReasoningBudgetTokens: null,
		reasoningAtBudget: null,
		nonReasoningOutputTokens: null,
		lastStreamSequence: 2,
		version: 3,
		createdAtUtc: 1,
		updatedAtUtc: 2,
		primaryLaunch: noBenchmarkLaunchFacts,
		...overrides,
	};
}

export function benchmarkRunDetailFixture(overrides: Partial<BenchmarkRunDetail> = {}): BenchmarkRunDetail {
	return {
		...benchmarkRunSummaryFixture(),
		primaryLaunchReceipt: null,
		primaryEnvironmentFacts: null,
		outputParts: [],
		primaryErrorMessage: null,
		startedAtUtc: 1,
		primaryCompletedAtUtc: 2,
		reasoningBudgetApplicable: null,
		review: null,
		artifacts: [],
		...overrides,
	};
}

/** A plain authored prompt item: the degenerate single-item project, which is what a pre-suite project reads as. */
export function benchmarkTaskItemFixture(overrides: Partial<BenchmarkTaskItem> = {}): BenchmarkTaskItem {
	return {
		id: "item-1",
		projectId: "project-1",
		parentItemId: null,
		index: 0,
		kind: "prompt",
		revision: 1,
		inputHash: "v1:hash-1",
		isLeaf: true,
		countsTowardScore: true,
		prompt: "Summarise the attached release notes.",
		referenceAnswer: null,
		verifierConfig: null,
		generatorConfig: null,
		version: 1,
		createdAtUtc: 1,
		updatedAtUtc: 1,
		...overrides,
	};
}

/** One complete, ranked cell of a single-item project — the shape a pre-suite project's history reads as. */
export function benchmarkCellFixture(overrides: Partial<BenchmarkCell> = {}): BenchmarkCell {
	return {
		cellKey: "cell:group-1:1",
		primaryModelName: "model.gguf",
		modelContentFingerprint: "v1:test",
		kvCacheType: null,
		agentDefinitionId: "agent-1",
		agentName: "agent",
		agentVersion: 1,
		reasoningBudgetTokens: null,
		repeatGroupId: null,
		repeatIndex: null,
		quality: 70,
		rank: 1,
		rankExclusionReason: null,
		items: [benchmarkCellItemFixture()],
		...overrides,
	};
}

/** One scored answer inside a cell, with no reasoning measured — the shape every pre-sweep run reads as. */
export function benchmarkCellItemFixture(overrides: Partial<BenchmarkCellItem> = {}): BenchmarkCellItem {
	return {
		runId: "run-1",
		taskItemId: "item-1",
		taskItemIndex: 0,
		qualityScore: 70,
		primaryStopReason: "stop",
		rankExclusionReason: null,
		reasoningTokens: null,
		durationMs: null,
		reasoningAtBudget: null,
		nonReasoningOutputTokens: null,
		...overrides,
	};
}
