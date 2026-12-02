// @vitest-environment jsdom

import { cleanup, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { listComparisonsQueryKey } from "@/core/api/generated/@tanstack/react-query.gen";
import { ConfirmProvider } from "@/core/ui/components/ConfirmProvider/ConfirmProvider";
import type { ComparisonReport } from "@/features/training/models/ComparisonModels";
import { acceptConfirm, cancelConfirm, openConfirm } from "@/test/ConfirmFlow";
import { renderWithProviders } from "@/test/RenderWithProviders";

const { comparisonsMock } = vi.hoisted(() => ({
	comparisonsMock: {
		useComparisonReports: vi.fn(),
		useDeleteComparison: vi.fn(),
		useTrainingEvaluations: vi.fn(),
	},
}));

vi.mock("@/features/training/queries/useTrainingComparisons", () => comparisonsMock);
vi.mock("@/features/training/components/ComparisonCreateDialog", () => ({
	ComparisonCreateDialog: () => null,
}));

import { ComparisonsPage } from "@/features/training/pages/ComparisonsPage";

const report: ComparisonReport = {
	id: "comparison-1",
	name: "Base versus tuned",
	baseEvaluationRunId: "evaluation-base",
	tunedEvaluationRunId: "evaluation-tuned",
	baseBenchmarkRunId: "benchmark-base",
	tunedBenchmarkRunId: "benchmark-tuned",
	trainingRunId: "training-run-1",
	version: 7,
	createdAtUtc: 1,
	deltas: {
		baseModelName: "base.gguf",
		tunedModelName: "tuned.gguf",
		baseScoredCount: 20,
		basePassedCount: 15,
		baseErroredCount: 0,
		tunedScoredCount: 20,
		tunedPassedCount: 18,
		tunedErroredCount: 0,
		judgedCount: 20,
		baseAccuracy: 0.75,
		tunedAccuracy: 0.9,
		accuracyDelta: 0.15,
		accuracyAvailable: true,
		unavailableReason: null,
		perKind: [
			{
				kind: "instruction",
				baseTotal: 10,
				basePassed: 7,
				baseErrored: 0,
				tunedTotal: 10,
				tunedPassed: 9,
				tunedErrored: 0,
				judgedTotal: 10,
				baseAccuracy: 0.7,
				tunedAccuracy: 0.9,
				accuracyDelta: 0.2,
			},
		],
		benchmark: {
			baseTokensPerSecond: 12,
			tunedTokensPerSecond: 14.25,
			tokensPerSecondDelta: 2.25,
			baseDurationMs: 800,
			tunedDurationMs: 700,
			baseUserScore: null,
			tunedUserScore: null,
			userScoreDelta: null,
			baseJudgeScore: 3.5,
			tunedJudgeScore: 4,
			judgeScoreDelta: 0.5,
		},
	},
};

describe("ComparisonsPage", () => {
	const deleteMutate = vi.fn();

	afterEach(cleanup);

	beforeEach(() => {
		vi.clearAllMocks();
		comparisonsMock.useComparisonReports.mockReturnValue({ data: [report] });
		comparisonsMock.useDeleteComparison.mockReturnValue({ mutate: deleteMutate });
		comparisonsMock.useTrainingEvaluations.mockReturnValue({ data: [] });
	});

	it("renders comparison accuracy and benchmark values from a report", async () => {
		renderWithProviders(
			<ConfirmProvider>
				<ComparisonsPage />
			</ConfirmProvider>,
			{ withRouter: true },
		);

		expect(await screen.findByRole("heading", { name: "Base versus tuned" })).toBeTruthy();
		expect(screen.getByText("instruction")).toBeTruthy();
		expect(screen.getByText("+20.0pp")).toBeTruthy();
		expect(screen.getByText("14.25")).toBeTruthy();
		expect(screen.getByText("+2.25")).toBeTruthy();
		expect(screen.getByText("Compare outputs live on the benchmarks page")).toBeTruthy();
		expect(screen.getByText("base.gguf · 15 of 20 samples matched")).toBeTruthy();
		expect(screen.queryByTestId("training-comparison-errored-warning")).toBeNull();
	});

	it("names the errored samples and warns that the match rates leave them out", async () => {
		const deltas = report.deltas;
		if (deltas == null) {
			throw new Error("The fixture report carries deltas.");
		}
		comparisonsMock.useComparisonReports.mockReturnValue({
			data: [{ ...report, deltas: { ...deltas, tunedErroredCount: 2, judgedCount: 18 } }],
		});

		renderWithProviders(
			<ConfirmProvider>
				<ComparisonsPage />
			</ConfirmProvider>,
			{ withRouter: true },
		);

		expect(await screen.findByText("tuned.gguf · 18 of 20 samples matched (2 errored)")).toBeTruthy();
		expect(screen.getByText("base.gguf · 15 of 20 samples matched")).toBeTruthy();
		expect(screen.getByTestId("training-comparison-errored-warning").textContent).toContain(
			"2 samples errored at the model provider",
		);
		expect(screen.getByTestId("training-comparison-errored-warning").textContent).toContain("only the 18 samples judged");
	});

	it("counts a sample errored on both sides once among the samples left out", async () => {
		const deltas = report.deltas;
		if (deltas == null) {
			throw new Error("The fixture report carries deltas.");
		}
		comparisonsMock.useComparisonReports.mockReturnValue({
			data: [{ ...report, deltas: { ...deltas, baseErroredCount: 1, tunedErroredCount: 1, judgedCount: 19 } }],
		});

		renderWithProviders(
			<ConfirmProvider>
				<ComparisonsPage />
			</ConfirmProvider>,
			{ withRouter: true },
		);

		const warning = await screen.findByTestId("training-comparison-errored-warning");
		expect(warning.textContent).toContain("1 samples errored at the model provider");
		expect(warning.textContent).toContain("only the 19 samples judged");
	});

	it("keeps both errored counts and the not-judged warning when nothing was judged on both sides", async () => {
		const deltas = report.deltas;
		if (deltas == null) {
			throw new Error("The fixture report carries deltas.");
		}
		comparisonsMock.useComparisonReports.mockReturnValue({
			data: [
				{
					...report,
					deltas: {
						...deltas,
						baseErroredCount: 20,
						basePassedCount: 0,
						tunedErroredCount: 3,
						tunedPassedCount: 15,
						judgedCount: 0,
						accuracyAvailable: false,
						unavailableReason: "No sample was judged on both sides.",
					},
				},
			],
		});

		renderWithProviders(
			<ConfirmProvider>
				<ComparisonsPage />
			</ConfirmProvider>,
			{ withRouter: true },
		);

		expect(await screen.findByText("No sample was judged on both sides.")).toBeTruthy();
		expect(screen.queryByTestId("training-comparison-accuracy-table")).toBeNull();
		expect(screen.getByText("base.gguf · 0 of 20 samples matched (20 errored)")).toBeTruthy();
		expect(screen.getByText("tuned.gguf · 15 of 20 samples matched (3 errored)")).toBeTruthy();
		const warning = screen.getByTestId("training-comparison-errored-warning");
		expect(warning.textContent).toContain("20 samples errored at the model provider");
		expect(warning.textContent).toContain("only the 0 samples judged");
	});

	it("shows a dash, not +0.0pp, for a kind with nothing judged on both sides", async () => {
		const deltas = report.deltas;
		const kind = deltas?.perKind[0];
		if (deltas == null || kind == null) {
			throw new Error("The fixture report carries a per-kind delta.");
		}
		comparisonsMock.useComparisonReports.mockReturnValue({
			data: [
				{
					...report,
					deltas: {
						...deltas,
						perKind: [{ ...kind, judgedTotal: 0, baseAccuracy: 0, tunedAccuracy: 0, accuracyDelta: 0 }],
					},
				},
			],
		});

		renderWithProviders(
			<ConfirmProvider>
				<ComparisonsPage />
			</ConfirmProvider>,
			{ withRouter: true },
		);

		const row = (await screen.findByText("instruction")).closest("tr");
		expect(row?.textContent).toBe("instruction———");
		expect(screen.queryByText("+0.0pp")).toBeNull();
	});

	it("keeps both report tables inside their own scroll containers", async () => {
		renderWithProviders(
			<ConfirmProvider>
				<ComparisonsPage />
			</ConfirmProvider>,
			{ withRouter: true },
		);
		const tables = await Promise.all(
			["training-comparison-accuracy-table", "training-comparison-benchmark-table"].map((testId) => screen.findByTestId(testId)),
		);
		for (const table of tables) {
			expect(table.closest(".mantine-TableScrollContainer-scrollContainer")).not.toBeNull();
		}
	});

	it("deletes a report with its identifier and expected version once the operator confirms, and nothing on cancel", async () => {
		renderWithProviders(
			<ConfirmProvider>
				<ComparisonsPage />
			</ConfirmProvider>,
			{ withRouter: true },
		);
		const button = await screen.findByRole("button", { name: "Delete" });

		const dialog = await openConfirm(button, "Delete this comparison report?");
		expect(dialog.textContent).toContain("'Base versus tuned' is deleted.");
		await cancelConfirm(button);
		expect(deleteMutate).not.toHaveBeenCalled();

		await openConfirm(button, "Delete this comparison report?");
		acceptConfirm();

		await waitFor(() => expect(deleteMutate).toHaveBeenCalledOnce());
		expect(deleteMutate).toHaveBeenCalledWith(
			{ path: { comparisonId: "comparison-1" }, body: { expectedVersion: 7 } },
			expect.objectContaining({ onError: expect.any(Function) }),
		);
	});

	it("sends the version the list holds when the operator confirms, not the one seen at the click", async () => {
		const { queryClient } = renderWithProviders(
			<ConfirmProvider>
				<ComparisonsPage />
			</ConfirmProvider>,
			{ withRouter: true },
		);
		const button = await screen.findByRole("button", { name: "Delete" });

		await openConfirm(button, "Delete this comparison report?");
		// A refetch lands while the dialog is open and bumps the report's version.
		queryClient.setQueryData(listComparisonsQueryKey(), { items: [{ id: "comparison-1", version: 8 }] });
		acceptConfirm();

		await waitFor(() =>
			expect(deleteMutate).toHaveBeenCalledWith(
				{ path: { comparisonId: "comparison-1" }, body: { expectedVersion: 8 } },
				expect.objectContaining({ onError: expect.any(Function) }),
			),
		);
	});
});
