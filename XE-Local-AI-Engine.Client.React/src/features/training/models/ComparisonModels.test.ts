import { describe, expect, it } from "vitest";

import {
	formatAccuracy,
	formatDelta,
	isEvaluationActive,
	isEvaluationUsable,
	toComparisonReport,
	toEvaluationRun,
} from "@/features/training/models/ComparisonModels";

describe("ComparisonModels", () => {
	it("coalesces the evaluation DTO's optional fields into required domain fields", () => {
		const run = toEvaluationRun({
			id: "e1",
			modelName: "base-model",
			targetKind: "InstalledModel",
			sourceArtifactId: null,
			datasetId: "d1",
			datasetContentFingerprint: "fp-1",
			status: "Running",
			totalCount: 10,
			scoredCount: 4,
			passedCount: 3,
			erroredCount: 1,
			perKind: [{ kind: "tool-call", total: 4, passed: 3, errored: 1 }],
			version: 2,
			createdAtUtc: 1,
			updatedAtUtc: 2,
		});

		expect(run.trainingRunId).toBeNull();
		expect(run.comparisonId).toBeNull();
		expect(run.errorMessage).toBeNull();
		expect(run.perKind).toEqual([{ kind: "tool-call", total: 4, passed: 3, errored: 1 }]);
		expect(run.erroredCount).toBe(1);
		// The frozen fingerprint rides through verbatim — it is what the drift warning compares against.
		expect(run.datasetId).toBe("d1");
		expect(run.datasetContentFingerprint).toBe("fp-1");
	});

	it("maps the evaluation target identity used to bind a tuned run to its staged artifact", () => {
		const run = toEvaluationRun({
			id: "e-artifact",
			modelName: "merged-Q4_K_M.gguf",
			targetKind: "StagedTrainingArtifact",
			sourceArtifactId: "artifact-1",
			datasetId: "d1",
			datasetContentFingerprint: "fp-1",
			status: "Succeeded",
			totalCount: 10,
			scoredCount: 10,
			passedCount: 9,
			erroredCount: 0,
			perKind: [],
			version: 2,
			createdAtUtc: 1,
			updatedAtUtc: 2,
		});

		expect(run.targetKind).toBe("StagedTrainingArtifact");
		expect(run.sourceArtifactId).toBe("artifact-1");
	});

	it("degrades an unrecognized status to Queued rather than throwing", () => {
		// A wire value this build does not know is not worth a blank page over.
		expect(
			toEvaluationRun({
				id: "e1",
				modelName: "m",
				targetKind: "InstalledModel",
				sourceArtifactId: null,
				datasetId: "d",
				datasetContentFingerprint: "fp",
				status: "Reticulating",
				totalCount: 1,
				scoredCount: 0,
				passedCount: 0,
				erroredCount: 0,
				perKind: [],
				version: 1,
				createdAtUtc: 1,
				updatedAtUtc: 1,
			}).status,
		).toBe("Queued");
	});

	it("keeps an unreadable deltas document as null instead of a fabricated zero report", () => {
		const report = toComparisonReport({
			id: "c1",
			name: "base vs tuned",
			baseEvaluationRunId: "e1",
			tunedEvaluationRunId: "e2",
			version: 1,
			createdAtUtc: 1,
			updatedAtUtc: 1,
		});

		expect(report.deltas).toBeNull();
		expect(report.baseBenchmarkRunId).toBeNull();
	});

	it("reports a dash rather than 0% when nothing was scored", () => {
		expect(formatAccuracy(0, 0)).toBe("—");
		expect(formatAccuracy(0.75, 4)).toBe("75.0%");
	});

	it("formats deltas as signed percentage points, and a dash when nothing was judged", () => {
		expect(formatDelta(0.125, 8)).toBe("+12.5pp");
		expect(formatDelta(-0.5, 8)).toBe("-50.0pp");
		expect(formatDelta(0, 0)).toBe("—");
	});

	it("treats only queued and running evaluations as active, and only fully attempted ones as usable", () => {
		expect(isEvaluationActive("Queued")).toBe(true);
		expect(isEvaluationActive("Running")).toBe(true);
		expect(isEvaluationActive("Succeeded")).toBe(false);

		const succeeded = { status: "Succeeded" as const, scoredCount: 3 };
		expect(isEvaluationUsable({ ...base, ...succeeded })).toBe(true);
		// A "succeeded" evaluation that scored nothing, or not every sample, is not a comparison input.
		expect(isEvaluationUsable({ ...base, ...succeeded, scoredCount: 0 })).toBe(false);
		expect(isEvaluationUsable({ ...base, ...succeeded, scoredCount: 2 })).toBe(false);
		expect(isEvaluationUsable({ ...base, ...succeeded, totalCount: 0, scoredCount: 0 })).toBe(false);
		// Errored samples are attempted: the server accepts an all-error evaluation and reports accuracy unavailable.
		expect(isEvaluationUsable({ ...base, ...succeeded, erroredCount: 3 })).toBe(true);
		expect(isEvaluationUsable({ ...base, ...succeeded, erroredCount: 2 })).toBe(true);
		expect(isEvaluationUsable({ ...base, status: "Failed", scoredCount: 3 })).toBe(false);
		expect(isEvaluationUsable(null)).toBe(false);
	});
});

const base = {
	id: "e1",
	trainingRunId: null,
	comparisonId: null,
	modelName: "m",
	targetKind: "InstalledModel",
	sourceArtifactId: null,
	datasetId: "d1",
	datasetContentFingerprint: "fp-1",
	status: "Succeeded" as const,
	totalCount: 3,
	scoredCount: 3,
	passedCount: 3,
	erroredCount: 0,
	perKind: [],
	errorMessage: null,
	version: 1,
};
