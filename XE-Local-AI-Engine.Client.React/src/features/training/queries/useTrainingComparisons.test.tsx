// @vitest-environment jsdom

// A report refused because another report bound one of its evaluations first (`EvaluationBound`) proves the dialog's
// evaluation list stale. With both rows terminal nothing polls, so the refused create is the only thing left to refetch it.

import { renderHook, waitFor } from "@testing-library/react";
import { HttpResponse, http } from "msw";
import { describe, expect, it } from "vitest";

import { useCreateComparison, useTrainingEvaluations } from "@/features/training/queries/useTrainingComparisons";
import { domainErrorRoute, localApiPath } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { createProvidersWrapper } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

setupMswServer();

const runId = "11111111-1111-4111-8111-111111111111";

describe("useCreateComparison", () => {
	it("refetches the evaluations when the node refuses the report as EvaluationBound", async () => {
		const evaluationReads: string[] = [];
		server.use(
			domainErrorRoute("post", "training/comparisons", 409, {
				code: "EvaluationBound",
				message: "The base evaluation is already part of a comparison report.",
			}),
			http.get(localApiPath("training/evaluations"), ({ request }) => {
				evaluationReads.push(new URL(request.url).searchParams.get("trainingRunId") ?? "");
				return HttpResponse.json({ items: [] });
			}),
		);
		const { wrapper } = createProvidersWrapper();

		// The dialog's own evaluation list observes the query, as it does while both rows sit terminal.
		const { result } = renderHook(() => ({ evaluations: useTrainingEvaluations(runId), create: useCreateComparison() }), {
			wrapper,
		});
		await waitFor(() => expect(result.current.evaluations.isSuccess).toBe(true));
		expect(evaluationReads).toEqual([runId]);

		result.current.create.mutate({
			body: {
				name: "base → tuned",
				baseEvaluationRunId: "22222222-2222-4222-8222-222222222222",
				tunedEvaluationRunId: "33333333-3333-4333-8333-333333333333",
			},
		});

		await waitFor(() => expect(result.current.create.isError).toBe(true));
		await waitFor(() => expect(evaluationReads).toEqual([runId, runId]));
	});
});
