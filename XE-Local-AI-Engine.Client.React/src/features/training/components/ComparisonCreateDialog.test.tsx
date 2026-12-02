// @vitest-environment jsdom

import { MantineProvider } from "@mantine/core";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { ComparisonCreateDialog } from "@/features/training/components/ComparisonCreateDialog";
import type { EvaluationRun } from "@/features/training/models/ComparisonModels";
import { testMantineTheme } from "@/test/MantineTestRender";

vi.mock("react-i18next", () => ({
	useTranslation: () => ({
		t: (key: string, defaultValue?: string, values?: Record<string, unknown>) =>
			(defaultValue ?? key).replace(/{{(\w+)}}/g, (match, name: string) =>
				values != null && name in values ? String(values[name]) : match,
			),
	}),
}));

const mocks = vi.hoisted(() => ({
	evaluations: [] as EvaluationRun[],
	createEvaluation: vi.fn(),
	createComparison: vi.fn(),
	noop: vi.fn(),
}));

vi.mock("@/features/training/hooks/useTrainingRunHub", () => ({ useTrainingRunHub: mocks.noop }));
vi.mock("@/features/benchmarks/queries/useBenchmarks", () => ({
	useBenchmarkProjects: () => ({ data: [] }),
	useBenchmarkRuns: () => ({ data: { items: [] } }),
}));
vi.mock("@/features/training/queries/useTrainingRuns", () => ({
	useTrainingRuns: () => ({ data: [{ id: "run-1", status: "Succeeded" }] }),
}));
vi.mock("@/features/training/queries/useTrainingComparisons", () => ({
	useComparisonSuggestion: () => ({
		data: {
			trainingRunId: "run-1",
			baseModelName: "base-model",
			tunedModelName: "tuned.gguf",
			tunedArtifactId: "artifact-1",
			baseEvaluationRunId: "old-base",
			tunedEvaluationRunId: "old-tuned",
			unavailableReason: null,
		},
	}),
	useTrainingEvaluations: () => ({ data: mocks.evaluations }),
	useRefreshEvaluations: () => mocks.noop,
	useCreateEvaluation: () => ({ isPending: false, mutate: mocks.createEvaluation }),
	useResumeEvaluation: () => ({ isPending: false, mutate: mocks.noop }),
	useCancelEvaluation: () => ({ isPending: false, isSuccess: false, mutate: mocks.noop }),
	useDeleteEvaluation: () => ({ isPending: false, mutate: mocks.noop }),
	useCreateComparison: () => ({ isPending: false, mutate: mocks.createComparison }),
}));
// This file renders the dialog outside the app shell, so there is no ConfirmProvider above it. The delete prompt is
// not what this test is about — it is covered by ComparisonCreateDialog.lifecycle.test.tsx against the real provider.
vi.mock("@/core/ui/hooks/useConfirm", () => ({ useConfirm: () => ({ confirm: mocks.noop }) }));

function evaluation(
	id: string,
	targetKind: string,
	sourceArtifactId: string | null,
	comparisonId: string | null,
	erroredCount = 0,
): EvaluationRun {
	return {
		id,
		trainingRunId: "run-1",
		comparisonId,
		modelName: targetKind === "InstalledModel" ? "base-model" : "tuned.gguf",
		targetKind,
		sourceArtifactId,
		datasetId: "dataset-1",
		datasetContentFingerprint: "v1:dataset",
		status: "Succeeded",
		totalCount: 1,
		scoredCount: 1,
		passedCount: erroredCount > 0 ? 0 : 1,
		erroredCount,
		perKind: [],
		errorMessage: null,
		version: 2,
	};
}

describe("ComparisonCreateDialog revalidation", () => {
	beforeEach(() => {
		mocks.evaluations = [
			evaluation("old-base", "InstalledModel", null, "comparison-old"),
			evaluation("old-tuned", "StagedTrainingArtifact", "artifact-1", "comparison-old"),
		];
		Object.defineProperty(window, "matchMedia", {
			writable: true,
			value: vi.fn().mockImplementation(() => ({ matches: false, addEventListener: vi.fn(), removeEventListener: vi.fn() })),
		});
		Object.defineProperty(window, "ResizeObserver", {
			writable: true,
			value: class ResizeObserverMock {
				observe = vi.fn();
				unobserve = vi.fn();
				disconnect = vi.fn();
			},
		});
	});

	afterEach(() => {
		cleanup();
		vi.clearAllMocks();
	});

	it("ignores bound evaluations and creates the report only from fresh ids", () => {
		const view = render(
			<MantineProvider env="test" theme={testMantineTheme}>
				<ComparisonCreateDialog
					artifact={{ id: "artifact-1", fileName: "tuned.gguf" }}
					freshEvaluations={true}
					initialRunId="run-1"
					onClose={vi.fn()}
					opened={true}
				/>
			</MantineProvider>,
		);

		const evaluateButtons = screen.getAllByRole("button", { name: "Evaluate" });
		expect(evaluateButtons).toHaveLength(2);
		const baseEvaluateButton = evaluateButtons[0];
		if (!baseEvaluateButton) {
			throw new Error("The fresh base evaluation action was not rendered.");
		}
		fireEvent.click(baseEvaluateButton);
		const baseCallbacks = mocks.createEvaluation.mock.calls[0]?.[1] as { onSuccess: (response: { id: string }) => void };
		baseCallbacks.onSuccess({ id: "fresh-base" });
		mocks.evaluations = [...mocks.evaluations, evaluation("fresh-base", "InstalledModel", null, null)];
		view.rerender(
			<MantineProvider env="test" theme={testMantineTheme}>
				<ComparisonCreateDialog
					artifact={{ id: "artifact-1", fileName: "tuned.gguf" }}
					freshEvaluations={true}
					initialRunId="run-1"
					onClose={vi.fn()}
					opened={true}
				/>
			</MantineProvider>,
		);

		fireEvent.click(screen.getByRole("button", { name: "Evaluate" }));
		const tunedCallbacks = mocks.createEvaluation.mock.calls[1]?.[1] as { onSuccess: (response: { id: string }) => void };
		tunedCallbacks.onSuccess({ id: "fresh-tuned" });
		mocks.evaluations = [...mocks.evaluations, evaluation("fresh-tuned", "StagedTrainingArtifact", "artifact-1", null)];
		view.rerender(
			<MantineProvider env="test" theme={testMantineTheme}>
				<ComparisonCreateDialog
					artifact={{ id: "artifact-1", fileName: "tuned.gguf" }}
					freshEvaluations={true}
					initialRunId="run-1"
					onClose={vi.fn()}
					opened={true}
				/>
			</MantineProvider>,
		);

		fireEvent.click(screen.getByRole("button", { name: "Create report" }));
		expect(mocks.createComparison).toHaveBeenCalledWith(
			expect.objectContaining({
				body: expect.objectContaining({ baseEvaluationRunId: "fresh-base", tunedEvaluationRunId: "fresh-tuned" }),
			}),
			expect.any(Object),
		);
	});

	it("drops a fresh selection that another report binds before this one is created", () => {
		const dialog = () => (
			<MantineProvider env="test" theme={testMantineTheme}>
				<ComparisonCreateDialog
					artifact={{ id: "artifact-1", fileName: "tuned.gguf" }}
					freshEvaluations={true}
					initialRunId="run-1"
					onClose={vi.fn()}
					opened={true}
				/>
			</MantineProvider>
		);
		const view = render(dialog());
		for (const [index, button] of screen.getAllByRole("button", { name: "Evaluate" }).entries()) {
			fireEvent.click(button);
			const callbacks = mocks.createEvaluation.mock.calls[index]?.[1] as { onSuccess: (response: { id: string }) => void };
			callbacks.onSuccess({ id: index === 0 ? "fresh-base" : "fresh-tuned" });
		}
		mocks.evaluations = [
			...mocks.evaluations,
			evaluation("fresh-base", "InstalledModel", null, null),
			evaluation("fresh-tuned", "StagedTrainingArtifact", "artifact-1", null),
		];
		view.rerender(dialog());
		expect(screen.getByRole("button", { name: "Create report" }).hasAttribute("disabled")).toBe(false);

		// The refetch after another client's report shows the fresh base evaluation bound to it.
		mocks.evaluations = mocks.evaluations.map((row) =>
			row.id === "fresh-base" ? { ...row, comparisonId: "comparison-other" } : row,
		);
		view.rerender(dialog());

		expect(screen.getByRole("button", { name: "Create report" }).hasAttribute("disabled")).toBe(true);
		expect(screen.getAllByRole("button", { name: "Evaluate" })).toHaveLength(1);
		fireEvent.click(screen.getByRole("button", { name: "Create report" }));
		expect(mocks.createComparison).not.toHaveBeenCalled();
	});

	it("skips evaluations an errored report binds, so evaluating again starts fresh ones", () => {
		mocks.evaluations = [
			evaluation("old-base", "InstalledModel", null, "comparison-old", 1),
			evaluation("old-tuned", "StagedTrainingArtifact", "artifact-1", "comparison-old"),
		];
		render(
			<MantineProvider env="test" theme={testMantineTheme}>
				<ComparisonCreateDialog
					artifact={{ id: "artifact-1", fileName: "tuned.gguf" }}
					initialRunId="run-1"
					onClose={vi.fn()}
					opened={true}
				/>
			</MantineProvider>,
		);

		// A report over either would be refused as `EvaluationBound`.
		expect(screen.queryByText("1 of 1 scored, 0 passed (1 errored)")).toBeNull();
		expect(screen.getByRole("button", { name: "Create report" }).hasAttribute("disabled")).toBe(true);
		const [base, tuned] = screen.getAllByRole("button", { name: "Evaluate" });
		fireEvent.click(base as HTMLElement);
		fireEvent.click(tuned as HTMLElement);
		expect(mocks.createEvaluation.mock.calls.map((call) => call[0])).toEqual([
			{ body: { trainingRunId: "run-1", target: "Base", artifactId: undefined } },
			{ body: { trainingRunId: "run-1", target: "Tuned", artifactId: "artifact-1" } },
		]);
	});

	it("labels and evaluates the artifact it was opened for, not the run's suggested one", () => {
		mocks.evaluations = [evaluation("suggested-tuned", "StagedTrainingArtifact", "artifact-1", null)];
		render(
			<MantineProvider env="test" theme={testMantineTheme}>
				<ComparisonCreateDialog
					artifact={{ id: "artifact-2", fileName: "second.gguf" }}
					initialRunId="run-1"
					onClose={vi.fn()}
					opened={true}
				/>
			</MantineProvider>,
		);

		expect(screen.getByText("second.gguf")).toBeTruthy();
		expect(screen.queryByText("tuned.gguf")).toBeNull();
		expect((screen.getByRole("textbox", { name: "Report name" }) as HTMLInputElement).value).toBe("base-model → second.gguf");
		const [, tuned] = screen.getAllByRole("button", { name: "Evaluate" });
		fireEvent.click(tuned as HTMLElement);
		expect(mocks.createEvaluation.mock.calls.map((call) => call[0])).toEqual([
			{ body: { trainingRunId: "run-1", target: "Tuned", artifactId: "artifact-2" } },
		]);
	});

	it("never takes a tuned evaluation that shares the base model's name for the base side", () => {
		mocks.evaluations = [{ ...evaluation("tuned", "StagedTrainingArtifact", "artifact-9", null), modelName: "base-model" }];
		render(
			<MantineProvider env="test" theme={testMantineTheme}>
				<ComparisonCreateDialog initialRunId="run-1" onClose={vi.fn()} opened={true} />
			</MantineProvider>,
		);

		// Both sides still offer Evaluate: the only row is neither the installed base nor the suggested artifact.
		expect(screen.getAllByRole("button", { name: "Evaluate" })).toHaveLength(2);
		expect(screen.queryByText("1 of 1 scored, 1 passed")).toBeNull();
	});

	it("names errored samples and accepts a fully attempted evaluation that judged nothing", () => {
		// A fresh element per render: React skips re-rendering an identical element object.
		const dialog = () => (
			<MantineProvider env="test" theme={testMantineTheme}>
				<ComparisonCreateDialog
					artifact={{ id: "artifact-1", fileName: "tuned.gguf" }}
					initialRunId="run-1"
					onClose={vi.fn()}
					opened={true}
				/>
			</MantineProvider>
		);
		mocks.evaluations = [
			evaluation("errored-base", "InstalledModel", null, null, 1),
			evaluation("tuned", "StagedTrainingArtifact", "artifact-1", null),
		];
		const view = render(dialog());

		// The server accepts it; the report then shows accuracy unavailable for the unjudged side.
		expect(screen.getByText("1 of 1 scored, 0 passed (1 errored)")).toBeTruthy();
		expect(screen.getByRole("button", { name: "Create report" }).hasAttribute("disabled")).toBe(false);

		// A side that did not attempt every sample is no comparison input.
		mocks.evaluations = [
			{ ...evaluation("partial-base", "InstalledModel", null, null), totalCount: 2 },
			evaluation("tuned", "StagedTrainingArtifact", "artifact-1", null),
		];
		view.rerender(dialog());

		expect(screen.getByRole("button", { name: "Create report" }).hasAttribute("disabled")).toBe(true);
	});
});
