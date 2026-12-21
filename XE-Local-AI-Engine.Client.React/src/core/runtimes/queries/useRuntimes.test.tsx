// @vitest-environment jsdom

// No hub says when a model's download or verification settles, so a runtime-models read that sees either change also
// re-reads the model list: that list is what offers the model to Set default, the kind and the chat picker.

import { act, renderHook, waitFor } from "@testing-library/react";
import { HttpResponse, http } from "msw";
import { describe, expect, it, vi } from "vitest";

import { listLocalModelsQueryKey } from "@/core/api/generated/@tanstack/react-query.gen";
import { useRuntimeModels } from "@/core/runtimes/queries/useRuntimes";
import { localApiPath } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { createProvidersWrapper } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

setupMswServer();

function model(verified: boolean, running: boolean) {
	return {
		routingModelId: "rt:vllm/qwen",
		runtimeId: "vllm",
		artifactKey: "qwen",
		displayName: "Qwen",
		state: "Downloaded",
		tested: false,
		verification: { verified, running, budgetSupported: false },
	};
}

async function readTwice(first: object, second: object): Promise<unknown[]> {
	let answer = first;
	server.use(
		http.get(localApiPath("runtimes/models"), () => HttpResponse.json({ models: [answer], runtimes: [], localPreparations: [] })),
	);
	const { wrapper, queryClient } = createProvidersWrapper();
	const invalidate = vi.spyOn(queryClient, "invalidateQueries");
	const { result } = renderHook(() => useRuntimeModels(), { wrapper });
	await waitFor(() => expect(result.current.data).toBeDefined());

	answer = second;
	await act(async () => {
		await result.current.refetch();
	});
	return invalidate.mock.calls.map(([filters]) => filters?.queryKey);
}

describe("useRuntimeModels", () => {
	it("re-reads the model list when a verification settles", async () => {
		expect(await readTwice(model(false, true), model(true, false))).toEqual([listLocalModelsQueryKey()]);
	});

	it("leaves the model list alone when nothing that decides the offer changed", async () => {
		expect(await readTwice(model(false, true), model(false, true))).toEqual([]);
	});
});
