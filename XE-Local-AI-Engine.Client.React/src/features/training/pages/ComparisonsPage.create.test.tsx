// @vitest-environment jsdom

// The list page opens the create dialog with no staged artifact of its own, yet the node evaluates a tuned side only by
// a staged artifact id. The dialog, the suggestion and the create call are real here; only the run list, benchmarks and
// the hub are stubbed.

import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { HttpResponse, http } from "msw";
import { describe, expect, it, vi } from "vitest";

import { ConfirmProvider } from "@/core/ui/components/ConfirmProvider/ConfirmProvider";
import { ComparisonsPage } from "@/features/training/pages/ComparisonsPage";
import { jsonRoute, localApiPath } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { renderWithProviders } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

setupMswServer();

const runId = "11111111-1111-4111-8111-111111111111";
const artifactId = "55555555-5555-4555-8555-555555555555";

vi.mock("@/features/training/hooks/useTrainingRunHub", () => ({
	useTrainingRunHub: () => ({ step: 0, totalSteps: 0, loss: null, phase: null }),
}));
vi.mock("@/features/benchmarks/queries/useBenchmarks", () => ({
	useBenchmarkProjects: () => ({ data: [] }),
	useBenchmarkRuns: () => ({ data: { items: [] } }),
}));
vi.mock("@/features/training/queries/useTrainingRuns", () => ({
	useTrainingRuns: () => ({ data: [{ id: runId, status: "Succeeded" }] }),
}));

describe("ComparisonsPage create dialog", () => {
	it("starts the tuned evaluation with the run's suggested staged artifact", async () => {
		const created: unknown[] = [];
		server.use(
			jsonRoute("get", "training/comparisons", { items: [] }),
			jsonRoute("get", "training/evaluations", { items: [] }),
			jsonRoute("get", "training/comparisons/suggest", {
				trainingRunId: runId,
				baseModelName: "base-model",
				tunedModelName: "tuned.gguf",
				tunedArtifactId: artifactId,
			}),
			http.post(localApiPath("training/evaluations"), async ({ request }) => {
				created.push(await request.json());
				return new HttpResponse(null, { status: 204 });
			}),
		);
		renderWithProviders(
			<ConfirmProvider>
				<ComparisonsPage />
			</ConfirmProvider>,
			{ withRouter: true },
		);

		fireEvent.click(await screen.findByRole("button", { name: "New comparison" }));
		const runPicker = await screen.findByRole("combobox", { name: "Training run" });
		fireEvent.click(runPicker);
		const dropdown = await waitFor(() => {
			const element = document.getElementById(runPicker.getAttribute("aria-controls") ?? "");
			if (element === null) {
				throw new Error("the run dropdown is not open yet");
			}
			return element;
		});
		fireEvent.click(await within(dropdown).findByRole("option", { name: `Succeeded · ${runId.slice(0, 8)}`, hidden: true }));

		await screen.findByText("tuned.gguf");
		const [, tunedEvaluate] = screen.getAllByRole("button", { name: "Evaluate" });
		if (tunedEvaluate == null) {
			throw new Error("The tuned side offers no Evaluate action.");
		}
		fireEvent.click(tunedEvaluate);

		await waitFor(() => expect(created).toEqual([{ trainingRunId: runId, target: "Tuned", artifactId }]));
	});
});
