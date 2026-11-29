// @vitest-environment jsdom

import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { XeLocalAiEngineClientEndpointsVllmV1VllmCustomModelReportResponse as VllmReport } from "@/core/api/generated";
import { VllmCustomModelPanel } from "@/features/node-settings/components/VllmCustomModelPanel";
import en from "@/locales/en.json";
import { jsonRoute } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { renderWithProviders } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

// The add panel: a search lists the Hub's hits and Check runs the node's pre-check on one; a pasted repo id runs it
// directly; a repo already added or in the catalog points at its row instead of the add form; below compute capability
// 12.0 the panel says the GPU generation is not yet validated.

const copy = en.pages.nodeSettings.vllm.custom;
const blackwell = { computeCapability: "12.0", memoryTotalMiB: 32607, driverVersion: "590.10" };

function report(overrides: Partial<VllmReport> = {}): VllmReport {
	return {
		repoId: "Qwen/Qwen3-4B-AWQ",
		revision: "d".repeat(40),
		license: "apache-2.0",
		isGated: false,
		isTrustedPublisher: true,
		isAccepted: true,
		refusals: [],
		warnings: [],
		downloadBytes: 2_670_000_000,
		manifestDigest: "e".repeat(64),
		gpuTotalMiB: 32607,
		model: {
			id: "custom-qwen-qwen3-4b-awq-0123abcd",
			architecture: "Qwen3ForCausalLM",
			modelType: "qwen3",
			quantization: "awq",
			minComputeCapability: "8.0",
			nativeMaxContext: 40960,
			maxModelLen: 16384,
			maxNumSeqs: 4,
			gpuMemoryGiB: 6.1,
			toolParser: "hermes",
			reasoningParser: "qwen3",
			capabilities: ["Tools"],
		},
		...overrides,
	};
}

/** Captures each pre-check request body. */
function captureInspects(): unknown[] {
	const bodies: unknown[] = [];
	server.events.on("request:start", async ({ request }) => {
		if (request.method === "POST" && request.url.endsWith("/vllm/custom/inspect")) {
			bodies.push(await request.clone().json());
		}
	});
	return bodies;
}

function renderPanel(gpu = blackwell, onShowModel = vi.fn()) {
	renderWithProviders(
		<VllmCustomModelPanel
			gpu={gpu}
			modelName={(id) => (id === "qwen3.5-9b-nvfp4" ? "Qwen3.5 9B NVFP4" : id)}
			onShowModel={onShowModel}
			onAdded={vi.fn()}
		/>,
	);
	return onShowModel;
}

setupMswServer();

describe("VllmCustomModelPanel", () => {
	afterEach(() => {
		cleanup();
		server.events.removeAllListeners();
	});

	it("searches the Hub with the clamped limit and checks a hit", async () => {
		const searches: string[] = [];
		server.events.on("request:start", ({ request }) => {
			if (request.url.includes("/vllm/custom/search")) {
				searches.push(new URL(request.url).search);
			}
		});
		const inspects = captureInspects();
		server.use(
			jsonRoute("get", "vllm/custom/search", {
				items: [
					{
						repoId: "Qwen/Qwen3-4B-AWQ",
						downloads: 1200,
						likes: 30,
						lastModified: "2026-10-01T00:00:00Z",
						isGated: false,
						license: "apache-2.0",
						isTrustedPublisher: true,
					},
					{
						repoId: "someone/qwen3-4b-awq-ft",
						downloads: 3,
						likes: 0,
						lastModified: "2026-11-01T00:00:00Z",
						isGated: true,
						license: null,
						isTrustedPublisher: false,
					},
				],
			}),
			jsonRoute("post", "vllm/custom/inspect", report()),
		);
		renderPanel();

		fireEvent.change(screen.getByRole("textbox", { name: copy.searchLabel }), { target: { value: " qwen3 awq " } });
		fireEvent.click(screen.getByRole("button", { name: copy.search }));
		const untrusted = await screen.findByTestId("vllm-custom-hit-someone/qwen3-4b-awq-ft");
		expect(within(untrusted).getByText(copy.untrustedPublisher)).toBeTruthy();
		expect(within(untrusted).getByText(copy.gated)).toBeTruthy();
		// The license column shows the hit's license and a dash only when the Hub declared none.
		expect(within(screen.getByTestId("vllm-custom-hit-Qwen/Qwen3-4B-AWQ")).getByText("apache-2.0")).toBeTruthy();
		expect(within(untrusted).getByText("—")).toBeTruthy();
		expect(searches).toEqual(["?q=qwen3%20awq&limit=30"]);

		fireEvent.click(within(screen.getByTestId("vllm-custom-hit-Qwen/Qwen3-4B-AWQ")).getByRole("button", { name: copy.check }));
		expect(await screen.findByTestId("vllm-custom-report")).toBeTruthy();
		expect(inspects).toEqual([{ repoId: "Qwen/Qwen3-4B-AWQ" }]);
	});

	it("says when a search matched nothing", async () => {
		server.use(jsonRoute("get", "vllm/custom/search", { items: [] }));
		renderPanel();

		fireEvent.change(screen.getByRole("textbox", { name: copy.searchLabel }), { target: { value: "nothing" } });
		fireEvent.click(screen.getByRole("button", { name: copy.search }));
		expect(await screen.findByText(copy.empty)).toBeTruthy();
	});

	it("checks a pasted repo id and returns to the results with Back", async () => {
		const inspects = captureInspects();
		server.use(jsonRoute("post", "vllm/custom/inspect", report()));
		renderPanel();

		fireEvent.change(screen.getByRole("textbox", { name: copy.pasteLabel }), { target: { value: " Qwen/Qwen3-4B-AWQ " } });
		fireEvent.click(screen.getByRole("button", { name: copy.check }));
		expect(await screen.findByTestId("vllm-custom-report")).toBeTruthy();
		expect(inspects).toEqual([{ repoId: "Qwen/Qwen3-4B-AWQ" }]);

		fireEvent.click(screen.getByRole("button", { name: copy.back }));
		await waitFor(() => expect(screen.queryByTestId("vllm-custom-report")).toBeNull());
	});

	it.each([
		["alreadyAddedId", "custom-qwen-qwen3-4b-awq-0123abcd", "This repo is already added as custom-qwen-qwen3-4b-awq-0123abcd."],
		["inCatalogId", "qwen3.5-9b-nvfp4", "This repo is the catalog model Qwen3.5 9B NVFP4; use its row instead."],
	])("points at the existing row instead of the form for %s", async (field, id, text) => {
		server.use(jsonRoute("post", "vllm/custom/inspect", report({ [field]: id })));
		const onShowModel = renderPanel();

		fireEvent.change(screen.getByRole("textbox", { name: copy.pasteLabel }), { target: { value: "Qwen/Qwen3-4B-AWQ" } });
		fireEvent.click(screen.getByRole("button", { name: copy.check }));
		const existing = await screen.findByTestId("vllm-custom-existing");
		expect(within(existing).getByText(text)).toBeTruthy();
		expect(screen.queryByTestId("vllm-custom-report")).toBeNull();

		fireEvent.click(within(existing).getByRole("button", { name: copy.showModel }));
		expect(onShowModel).toHaveBeenCalledWith(id);
	});

	it("says the GPU generation is not yet validated below compute capability 12.0 only", () => {
		renderPanel({ computeCapability: "8.9", memoryTotalMiB: 24564, driverVersion: "590.10" });
		expect(screen.getByTestId("vllm-custom-not-validated").textContent).toBe(copy.notValidated);
		cleanup();

		renderPanel();
		expect(screen.queryByTestId("vllm-custom-not-validated")).toBeNull();
	});
});
