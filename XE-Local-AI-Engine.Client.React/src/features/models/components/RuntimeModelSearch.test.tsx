// @vitest-environment jsdom

import { screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import type {
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeSearchResponse as RuntimeSearch,
	XeLocalAiEngineProvidersAbstractionsRuntimesRuntimeSetupState as SetupState,
} from "@/core/api/generated";
import { RuntimeModelSearch } from "@/features/models/components/RuntimeModelSearch";
import { renderWithProviders } from "@/test/RenderWithProviders";

// Q-E: Simple mode searches and lists only ready runtimes, gives a runtime that needs setting up one line linking to
// Settings, and hides an unsupported one; Advanced mode lists every runtime with its state line.

function runtime(runtimeId: string, state: SetupState, canManage = true): Runtime {
	return {
		runtimeId,
		displayName: runtimeId === "vllm" ? "vLLM" : "llama.cpp",
		formats: [],
		residency: "FitEstimatedPool",
		requiresTurnLease: false,
		verification: "OptionalBadge",
		canManage,
		setup: {
			state,
			reason: state === "Unsupported" ? "No NVIDIA GPU." : null,
			diskFootprint: "",
			supported: state !== "Unsupported",
			canInstall: true,
			prerequisites: [],
			install: { phase: "Idle", isRunning: false, logLines: [] },
			installedComponents: [],
			mismatches: [],
			probeIndeterminate: false,
		},
	};
}

const result: RuntimeSearch = {
	sections: [
		{
			runtimeId: "vllm",
			displayName: "vLLM",
			formats: ["Safetensors"],
			hits: [
				{
					repo: "org/model",
					downloads: 5,
					likes: 1,
					lastModified: "2026-10-01T00:00:00Z",
					isGated: true,
					isTrustedPublisher: false,
					compatibility: "InspectionRequired",
					compatibilityReasons: [],
				},
			],
		},
	],
	catalog: [],
};

// The in-memory router mounts the page after its first render, so each test waits for the panel.
async function renderSearch(
	runtimes: Runtime[],
	simple: boolean,
	installedStates: ReadonlyMap<string, string> = new Map(),
	search: RuntimeSearch = result,
): Promise<void> {
	renderWithProviders(
		<RuntimeModelSearch
			runtimes={runtimes}
			simple={simple}
			result={search}
			isSearching={false}
			error={null}
			query=""
			onSearch={vi.fn()}
			installedStates={installedStates}
			testedFit={new Map()}
			addingCatalogId={null}
			onInspect={vi.fn()}
			onAddCurated={vi.fn()}
		/>,
		{ withRouter: true },
	);
	await screen.findByTestId("runtime-model-search");
}

describe("RuntimeModelSearch in simple mode", () => {
	it.each<[SetupState, "section" | "setup" | "hidden"]>([
		["Ready", "section"],
		["UpdateAvailable", "section"],
		["NotInstalled", "setup"],
		["Installing", "setup"],
		["UpdateRequired", "setup"],
		["RepairRequired", "setup"],
		["Removing", "setup"],
		["Failed", "setup"],
		["Unsupported", "hidden"],
	])("shows a %s runtime as %s", async (state, expected) => {
		await renderSearch([runtime("vllm", state)], true);

		const section = screen.queryByTestId("runtime-section-vllm");
		const setupLine = screen.queryByTestId("runtime-setup-line-vllm");
		expect(section !== null).toBe(expected === "section");
		expect(setupLine !== null).toBe(expected === "setup");
		if (setupLine) {
			expect(within(setupLine).getByText("vLLM is not set up on this node.")).toBeTruthy();
			expect(within(setupLine).getByRole("link", { name: "Set up in Settings" }).getAttribute("href")).toBe(
				"/node-settings?section=runtimes",
			);
		}
		if (section) {
			expect(within(section).getByRole("button", { name: "Add org/model to vLLM" })).toBeTruthy();
		}
	});

	// llama.cpp acquires its binary on first use, so the engine does not install it and NotInstalled still serves.
	it("counts a runtime the engine does not install as ready while it is not installed", async () => {
		await renderSearch([runtime("llamacpp", "NotInstalled", false)], true);

		expect(screen.getByTestId("runtime-section-llamacpp")).toBeTruthy();
		expect(screen.queryByTestId("runtime-setup-line-llamacpp")).toBeNull();
	});
});

describe("RuntimeModelSearch in advanced mode", () => {
	it("lists every runtime with its state line, the hits' badges and an unsupported runtime's reason", async () => {
		await renderSearch([runtime("vllm", "NotInstalled"), runtime("llamacpp", "Unsupported")], false);

		const vllm = screen.getByTestId("runtime-section-vllm");
		expect(within(vllm).getByText("Not set up")).toBeTruthy();
		expect(within(vllm).getByRole("link", { name: "Set up in Settings" })).toBeTruthy();
		expect(within(vllm).getByText("Gated")).toBeTruthy();
		expect(within(vllm).getByText("Unverified publisher")).toBeTruthy();
		expect(within(vllm).getByText("Check required")).toBeTruthy();

		const llama = screen.getByTestId("runtime-section-llamacpp");
		expect(within(llama).getByText("Not supported here: No NVIDIA GPU.")).toBeTruthy();
		expect(screen.queryByTestId("runtime-setup-line-vllm")).toBeNull();
	});
});

describe("RuntimeModelSearch catalog", () => {
	const catalog: RuntimeSearch = {
		sections: [],
		catalog: [
			{
				catalogModelId: "qwen",
				displayName: "Qwen",
				gguf: { repo: "org/Qwen-GGUF", tested: true, testedQuant: "Q4_K_M", testedArtifactKey: "org/Qwen-GGUF:Q4_K_M" },
				vllm: {
					artifactKey: "qwen-nvfp4",
					catalogModelId: "qwen-nvfp4",
					displayName: "Qwen NVFP4",
					repo: "org/Qwen-NVFP4",
					approxDownloadBytes: 1,
					gpuMemoryGiB: 13,
					minComputeCapability: "12.0",
				},
			},
		],
	};
	const runtimes = [runtime("llamacpp", "Ready"), runtime("vllm", "Ready")];

	it("says Installed only for a downloaded model, and hides a curated Add for any model the node has", async () => {
		await renderSearch(
			runtimes,
			false,
			new Map([
				["rt:llamacpp/org/Qwen-GGUF:Q4_K_M", "Downloading"],
				["rt:vllm/qwen-nvfp4", "Missing"],
			]),
			catalog,
		);

		expect(within(screen.getByTestId("catalog-row-gguf")).queryByText("Installed")).toBeNull();
		expect(within(screen.getByTestId("catalog-row-vllm")).queryByText("Installed")).toBeNull();
		expect(within(screen.getByTestId("catalog-row-vllm")).queryByRole("button")).toBeNull();
	});

	it("says Installed for a downloaded model", async () => {
		await renderSearch(runtimes, false, new Map([["rt:llamacpp/org/Qwen-GGUF:Q4_K_M", "Downloaded"]]), catalog);

		expect(within(screen.getByTestId("catalog-row-gguf")).getByText("Installed")).toBeTruthy();
	});
});
