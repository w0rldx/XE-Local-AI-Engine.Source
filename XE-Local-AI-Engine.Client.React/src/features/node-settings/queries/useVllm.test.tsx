// @vitest-environment jsdom

import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { XeLocalAiEngineClientEndpointsVllmV1VllmStatusResponse as VllmStatus } from "@/core/api/generated";
import {
	useAddVllmCustomModel,
	useInstallVllmRuntime,
	useSearchVllmCustomModels,
	useVllmStatus,
} from "@/features/node-settings/queries/useVllm";
import { jsonRoute } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { createProvidersWrapper } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

// The vLLM status poll runs fast only while something on the card is mid-flight, and a mutation writes the status the
// node answered with straight into the cache instead of reading it again.

function status(overrides: Partial<VllmStatus> = {}): VllmStatus {
	return {
		state: "Ready",
		diskFootprint: "About 19 GB.",
		supported: true,
		canInstall: true,
		prerequisites: [],
		phase: "Idle",
		isRunning: false,
		logLines: [],
		mismatches: [],
		models: [],
		unrecordedDirectories: [],
		managedConnectionSuppressed: false,
		server: { phase: "Stopped", leases: 0 },
		...overrides,
	};
}

const model = {
	id: "m",
	displayName: "M",
	repo: "org/m",
	revision: "a".repeat(40),
	license: "Apache-2.0",
	approxDownloadBytes: 1,
	gpuMemoryGiB: 1,
	minComputeCapability: "12.0",
	maxModelLen: 1,
	maxNumSeqs: 1,
	capabilities: [],
	isCustom: false,
	isTrustedPublisher: true,
	supportsTools: false,
	supportsVision: false,
	supportsReasoning: false,
	state: "Downloaded",
	verified: false,
	verifying: false,
	budgetSupported: false,
	gpuMemoryExplicit: false,
};

setupMswServer();

describe("useVllm", () => {
	afterEach(() => {
		server.events.removeAllListeners();
		vi.useRealTimers();
	});

	/** Mounts the status hook against `body` and counts its reads. */
	async function mountStatus(body: VllmStatus): Promise<() => number> {
		let reads = 0;
		server.events.on("request:start", ({ request }) => {
			if (request.method === "GET" && request.url.endsWith("/vllm/status")) {
				reads += 1;
			}
		});
		server.use(jsonRoute("get", "vllm/status", body));
		const { result } = renderHook(() => useVllmStatus(), { wrapper: createProvidersWrapper().wrapper });
		await waitFor(() => expect(result.current.data).toBeDefined());
		return () => reads;
	}

	it.each([
		["an install", status({ state: "Installing", isRunning: true })],
		["a removal", status({ state: "Removing" })],
		["a server start", status({ server: { phase: "Starting", leases: 0 } })],
		["a server stop", status({ server: { phase: "Draining", leases: 0 } })],
		["a download", status({ models: [{ ...model, state: "Downloading" }] })],
		["a verification", status({ models: [{ ...model, verifying: true }] })],
	])("polls every 5 seconds while %s is in flight", async (_name, body) => {
		vi.useFakeTimers({ shouldAdvanceTime: true });
		const reads = await mountStatus(body);
		const first = reads();
		await vi.advanceTimersByTimeAsync(5_100);
		await waitFor(() => expect(reads()).toBeGreaterThan(first));
	});

	// A chat turn starts the server and the idle timer stops it behind the card's back, so a settled card still polls.
	it("keeps polling every 10 seconds while nothing is in flight, a serving server included", async () => {
		vi.useFakeTimers({ shouldAdvanceTime: true });
		const reads = await mountStatus(status({ server: { phase: "Ready", leases: 2 } }));
		const first = reads();
		await vi.advanceTimersByTimeAsync(5_100);
		expect(reads()).toBe(first);
		await vi.advanceTimersByTimeAsync(5_000);
		await waitFor(() => expect(reads()).toBeGreaterThan(first));
	});

	it("writes the status a mutation answers with into the status cache without reading it again", async () => {
		const answered = status({ state: "Installing", isRunning: true, phase: "AcquiringUv" });
		let reads = 0;
		server.events.on("request:start", ({ request }) => {
			if (request.method === "GET") {
				reads += 1;
			}
		});
		server.use(jsonRoute("get", "vllm/status", status()), jsonRoute("post", "vllm/runtime/install", answered));
		const { wrapper } = createProvidersWrapper();
		const { result } = renderHook(() => ({ status: useVllmStatus(), install: useInstallVllmRuntime() }), { wrapper });
		await waitFor(() => expect(result.current.status.data?.state).toBe("Ready"));
		const readsBefore = reads;

		act(() => result.current.install.mutate({}));
		await waitFor(() => expect(result.current.status.data).toEqual(answered));
		expect(reads).toBe(readsBefore);
	});

	it("writes the status an add answers with into the status cache without reading it again", async () => {
		const answered = status({ models: [{ ...model, id: "custom-org-m-0123abcd", state: "Downloading", isCustom: true }] });
		let reads = 0;
		server.events.on("request:start", ({ request }) => {
			if (request.method === "GET") {
				reads += 1;
			}
		});
		server.use(
			jsonRoute("get", "vllm/status", status()),
			jsonRoute("post", "vllm/custom", { id: "custom-org-m-0123abcd", status: answered }),
		);
		const { wrapper } = createProvidersWrapper();
		const { result } = renderHook(() => ({ status: useVllmStatus(), add: useAddVllmCustomModel() }), { wrapper });
		await waitFor(() => expect(result.current.status.data).toBeDefined());
		const readsBefore = reads;

		act(() =>
			result.current.add.mutate({
				body: { repoId: "org/m", revision: "a".repeat(40), manifestDigest: "b".repeat(64), confirmedDownloadBytes: 1 },
			}),
		);
		await waitFor(() => expect(result.current.status.data).toEqual(answered));
		expect(reads).toBe(readsBefore);
	});

	it("searches only for a non-empty query", async () => {
		const searches: string[] = [];
		server.events.on("request:start", ({ request }) => {
			if (request.url.includes("/vllm/custom/search")) {
				searches.push(new URL(request.url).search);
			}
		});
		server.use(jsonRoute("get", "vllm/custom/search", { items: [] }));
		const { wrapper } = createProvidersWrapper();
		const { result, rerender } = renderHook(({ query }) => useSearchVllmCustomModels(query), {
			wrapper,
			initialProps: { query: "" },
		});
		expect(result.current.fetchStatus).toBe("idle");

		rerender({ query: "qwen" });
		await waitFor(() => expect(result.current.data).toEqual({ items: [] }));
		expect(searches).toEqual(["?q=qwen&limit=30"]);
	});
});
