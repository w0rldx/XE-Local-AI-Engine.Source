// @vitest-environment jsdom

// Installing or removing a runtime changes which models the node lists and offers, so both model lists are read again.

import { act, renderHook } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import {
	listLocalModelsQueryKey,
	listRuntimeModelsQueryKey,
	listRuntimeVersionsQueryKey,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { useRuntimeAction } from "@/core/runtimes/queries/useRuntimeAction";
import { jsonRoute } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { createProvidersWrapper } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

setupMswServer();

describe("useRuntimeAction", () => {
	it("re-reads the version inventory and both model lists after an action", async () => {
		server.use(
			jsonRoute("post", "runtimes/vllm/remove", {
				runtimeId: "vllm",
				displayName: "vLLM",
				formats: ["Safetensors"],
				residency: "FixedFootprintTenant",
				requiresTurnLease: true,
				verification: "RequiredBeforeOffer",
				canManage: true,
			}),
		);
		const { wrapper, queryClient } = createProvidersWrapper();
		const invalidate = vi.spyOn(queryClient, "invalidateQueries");
		const { result } = renderHook(() => useRuntimeAction(), { wrapper });

		await act(async () => {
			await result.current.mutateAsync({ path: { runtimeId: "vllm", action: "remove" } });
		});

		expect(invalidate.mock.calls.map(([filters]) => filters?.queryKey)).toEqual(
			expect.arrayContaining([
				listRuntimeModelsQueryKey(),
				listLocalModelsQueryKey(),
				listRuntimeVersionsQueryKey({ path: { runtimeId: "vllm" } }),
			]),
		);
	});
});
