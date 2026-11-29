// @vitest-environment jsdom

import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type {
	XeLocalAiEngineClientEndpointsVllmV1VllmModelResponse as VllmModel,
	XeLocalAiEngineClientEndpointsVllmV1VllmStatusResponse as VllmStatus,
} from "@/core/api/generated";
import de from "@/locales/de.json";
import en from "@/locales/en.json";
import { domainErrorRoute, jsonRoute } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { renderWithProviders } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

// The managed vLLM card: unsupported platforms get the reason and no actions; a supported one shows the prerequisites,
// the disk footprint before install and the install flow; the server state with its failure tail and a Stop that
// confirms before forcing a busy server; and the catalog models whose actions issue the matching route, with the node's
// typed 409 refusal surfaced in its own words.

const { toastMock } = vi.hoisted(() => ({
	toastMock: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn(), progress: vi.fn() },
}));

vi.mock("@/core/ui/notifications/Toast", () => ({ toast: toastMock }));

import { VllmRuntimeCard } from "@/features/node-settings/components/VllmRuntimeCard";

const copy = en.pages.nodeSettings.vllm;
const statusPath = "vllm/status";
const footprint = "About 19 GB; up to about 29 GB if the uv cache is on another filesystem.";

function model(overrides: Partial<VllmModel> = {}): VllmModel {
	return {
		id: "qwen3.5-9b-nvfp4",
		displayName: "Qwen3.5 9B NVFP4",
		repo: "RedHatAI/Qwen3.5-9B-NVFP4",
		revision: "a".repeat(40),
		license: "Apache-2.0",
		approxDownloadBytes: 8 * 1024 ** 3,
		gpuMemoryGiB: 13.4,
		minComputeCapability: "12.0",
		maxModelLen: 16384,
		maxNumSeqs: 4,
		capabilities: ["Tools", "Reasoning", "ThinkingSwitch"],
		isCustom: false,
		isTrustedPublisher: true,
		supportsTools: true,
		supportsVision: false,
		supportsReasoning: true,
		state: "NotDownloaded",
		verified: false,
		verifying: false,
		budgetSupported: false,
		gpuMemoryExplicit: false,
		...overrides,
	};
}

function status(overrides: Partial<VllmStatus> = {}): VllmStatus {
	return {
		state: "NotInstalled",
		reason: null,
		diskFootprint: footprint,
		supported: true,
		canInstall: true,
		prerequisites: [
			{ key: "platform", satisfied: true, detail: "Linux x64." },
			{ key: "free-disk", satisfied: true, detail: "120 GB free (19 GB required)." },
		],
		gpu: { computeCapability: "12.0", memoryTotalMiB: 32607, driverVersion: "590.10" },
		phase: "Idle",
		isRunning: false,
		logLines: [],
		mismatches: [],
		models: [model()],
		unrecordedDirectories: [],
		managedConnectionSuppressed: false,
		server: { phase: "Stopped", leases: 0 },
		...overrides,
	};
}

const installed = {
	pythonMinor: "3.14",
	profileRevision: 1,
	rid: "linux-x64",
	uvVersion: "0.13.6",
	pythonVersion: "3.14.1",
	vllmVersion: "0.34.0",
	torchVersion: "2.14.0",
	torchCudaVersion: "13.0",
	flashInferVersion: "0.7.3",
	installedAtUtc: "2026-11-28T10:00:00Z",
};

/** Records every non-GET request as "METHOD path?query", so a test asserts exactly which mutation the card issued. */
function recordMutations(): readonly string[] {
	const calls: string[] = [];
	server.events.on("request:start", ({ request }) => {
		if (request.method !== "GET") {
			const url = new URL(request.url);
			calls.push(`${request.method} ${url.pathname.replace("/api/local/v1/", "")}${url.search}`);
		}
	});
	return calls;
}

setupMswServer();

describe("VllmRuntimeCard", () => {
	beforeEach(() => {
		toastMock.error.mockClear();
	});

	afterEach(() => {
		cleanup();
		server.events.removeAllListeners();
	});

	it("shows the unsupported reason and the prerequisite rows with no action on an unsupported node", async () => {
		const reason = "This node has more than one NVIDIA GPU; multi-GPU nodes are not supported.";
		server.use(
			jsonRoute(
				"get",
				statusPath,
				status({
					state: "Unsupported",
					supported: false,
					canInstall: false,
					reason,
					prerequisites: [{ key: "nvidia-gpu", satisfied: false, detail: "2 NVIDIA GPUs found." }],
				}),
			),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const unsupported = await screen.findByTestId("vllm-unsupported");
		expect(within(unsupported).getByText(copy.unsupportedTitle)).toBeTruthy();
		expect(within(unsupported).getByText(reason)).toBeTruthy();
		expect(within(unsupported).getByText(copy.prerequisites["nvidia-gpu"])).toBeTruthy();
		expect(within(unsupported).getByText("2 NVIDIA GPUs found.")).toBeTruthy();
		expect(screen.queryByRole("button")).toBeNull();
		expect(screen.queryByTestId("vllm-models")).toBeNull();
	});

	it("still lists a downloaded model with its Delete on an unsupported node, without Download or Verify", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute(
				"get",
				statusPath,
				status({
					state: "Unsupported",
					supported: false,
					canInstall: false,
					reason: "No NVIDIA GPU was found.",
					gpu: null,
					installed,
					models: [
						model({ state: "Downloaded", verified: true }),
						model({ id: "other", displayName: "Model B", state: "NotDownloaded" }),
					],
				}),
			),
			jsonRoute("delete", "vllm/models/qwen3.5-9b-nvfp4", status({ state: "Unsupported", supported: false, models: [model()] })),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-qwen3.5-9b-nvfp4");
		expect(screen.queryByTestId("vllm-model-other")).toBeNull();
		expect(within(row).queryByRole("button", { name: copy.models.download })).toBeNull();
		expect(within(row).queryByRole("button", { name: copy.models.verify })).toBeNull();
		fireEvent.click(within(row).getByRole("button", { name: copy.models.delete }));
		fireEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: copy.models.deleteConfirm }));

		await waitFor(() => expect(calls).toEqual(["DELETE vllm/models/qwen3.5-9b-nvfp4"]));
	});

	it("shows the disk footprint before install and installs on click with the status the node returned", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute("get", statusPath, status()),
			jsonRoute(
				"post",
				"vllm/runtime/install",
				status({ state: "Installing", isRunning: true, phase: "InstallingPackages", logLines: ["Resolved 208 packages"] }),
			),
		);
		renderWithProviders(<VllmRuntimeCard />);

		expect(await screen.findByText(copy.diskFootprint.replace("{{footprint}}", footprint))).toBeTruthy();
		expect(screen.getByText(copy.prerequisites["free-disk"])).toBeTruthy();
		fireEvent.click(screen.getByRole("button", { name: copy.install }));

		expect(await screen.findByTestId("vllm-install-phase")).toHaveProperty("textContent", copy.phases.InstallingPackages);
		expect(screen.getByText("Resolved 208 packages")).toBeTruthy();
		expect(screen.getByRole("button", { name: copy.cancel })).toBeTruthy();
		expect(screen.queryByRole("button", { name: copy.install })).toBeNull();
		expect(calls).toEqual(["POST vllm/runtime/install"]);
	});

	it("disables Install while a prerequisite is missing", async () => {
		server.use(jsonRoute("get", statusPath, status({ canInstall: false })));
		renderWithProviders(<VllmRuntimeCard />);

		expect(((await screen.findByRole("button", { name: copy.install })) as HTMLButtonElement).disabled).toBe(true);
	});

	it("keeps the repair enabled for a runtime that needs one, even with too little disk for an install", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute("get", statusPath, status({ state: "RepairRequired", canInstall: false, installed })),
			jsonRoute("post", "vllm/runtime/install", status({ state: "Ready", installed })),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const repair = (await screen.findByRole("button", { name: copy.install })) as HTMLButtonElement;
		expect(repair.disabled).toBe(false);
		fireEvent.click(repair);
		await waitFor(() => expect(calls).toEqual(["POST vllm/runtime/install"]));
	});

	it("cancels a running install", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute("get", statusPath, status({ state: "Installing", isRunning: true, phase: "AcquiringUv" })),
			jsonRoute("post", "vllm/runtime/cancel", status()),
		);
		renderWithProviders(<VllmRuntimeCard />);

		fireEvent.click(await screen.findByRole("button", { name: copy.cancel }));
		expect(await screen.findByRole("button", { name: copy.install })).toBeTruthy();
		expect(calls).toEqual(["POST vllm/runtime/cancel"]);
	});

	it("offers Update for an out-of-date runtime and removes only after the confirmation", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute("get", statusPath, status({ state: "UpdateRequired", installed })),
			jsonRoute("delete", "vllm/runtime", status()),
		);
		renderWithProviders(<VllmRuntimeCard />);

		expect(await screen.findByRole("button", { name: copy.update })).toBeTruthy();
		expect(screen.queryByText(copy.diskFootprint.replace("{{footprint}}", footprint))).toBeNull();
		fireEvent.click(screen.getByRole("button", { name: copy.remove }));
		const dialog = await screen.findByRole("dialog");
		expect(within(dialog).getByText(copy.removeConfirmBody)).toBeTruthy();
		expect(calls).toEqual([]);

		fireEvent.click(within(dialog).getByRole("button", { name: copy.removeConfirm }));
		expect(await screen.findByRole("button", { name: copy.install })).toBeTruthy();
		expect(calls).toEqual(["DELETE vllm/runtime"]);
	});

	it("surfaces the node's own words when an install is refused", async () => {
		const message = "Only 4.0 GB free; 19 GB is required.";
		server.use(
			jsonRoute("get", statusPath, status()),
			domainErrorRoute("post", "vllm/runtime/install", 409, { reason: "disk", message }),
		);
		renderWithProviders(<VllmRuntimeCard />);

		fireEvent.click(await screen.findByRole("button", { name: copy.install }));
		await waitFor(() => expect(toastMock.error).toHaveBeenCalledWith(message));
	});

	it("shows a starting server with the model name and elapsed seconds", async () => {
		server.use(
			jsonRoute(
				"get",
				statusPath,
				status({
					state: "Ready",
					installed,
					server: { phase: "Starting", modelId: "qwen3.5-9b-nvfp4", leases: 1, startedAtUtc: new Date().toISOString() },
				}),
			),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const serverSection = await screen.findByTestId("vllm-server");
		expect(within(serverSection).getByText(copy.server.phases.Starting)).toBeTruthy();
		expect(within(serverSection).getByText(/^Starting Qwen3\.5 9B NVFP4 · \d+ s$/)).toBeTruthy();
	});

	it("stops an idle running server at once, without force", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute(
				"get",
				statusPath,
				status({ state: "Ready", installed, server: { phase: "Ready", modelId: "qwen3.5-9b-nvfp4", leases: 0 } }),
			),
			jsonRoute("post", "vllm/server/stop", status({ state: "Ready", installed })),
		);
		renderWithProviders(<VllmRuntimeCard />);

		expect(
			await screen.findByText(copy.server.running_other.replace("{{model}}", "Qwen3.5 9B NVFP4").replace("{{count}}", "0")),
		).toBeTruthy();
		fireEvent.click(screen.getByRole("button", { name: copy.server.stop }));
		expect(await screen.findByText(copy.server.phases.Stopped)).toBeTruthy();
		expect(screen.queryByRole("dialog")).toBeNull();
		expect(calls).toEqual(["POST vllm/server/stop?force=false"]);
	});

	it("forces the stop of a busy server only after the confirmation", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute(
				"get",
				statusPath,
				status({ state: "Ready", installed, server: { phase: "Ready", modelId: "qwen3.5-9b-nvfp4", leases: 1 } }),
			),
			jsonRoute("post", "vllm/server/stop", status({ state: "Ready", installed })),
		);
		renderWithProviders(<VllmRuntimeCard />);

		expect(
			await screen.findByText(copy.server.running_one.replace("{{model}}", "Qwen3.5 9B NVFP4").replace("{{count}}", "1")),
		).toBeTruthy();
		fireEvent.click(screen.getByRole("button", { name: copy.server.stop }));
		const dialog = await screen.findByRole("dialog");
		expect(within(dialog).getByText(copy.server.forceStopConfirmBody)).toBeTruthy();
		expect(calls).toEqual([]);

		fireEvent.click(within(dialog).getByRole("button", { name: copy.server.forceStopConfirm }));
		await waitFor(() => expect(calls).toEqual(["POST vllm/server/stop?force=true"]));
	});

	it("shows an unverified stop with its failure and a collapsed output tail", async () => {
		server.use(
			jsonRoute(
				"get",
				statusPath,
				status({
					state: "Ready",
					installed,
					server: {
						phase: "StopUnverified",
						leases: 0,
						lastFailure: "The vLLM process exited unexpectedly.",
						lastFailureTail: "CUDA error: out of memory",
					},
				}),
			),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const serverSection = await screen.findByTestId("vllm-server");
		expect(within(serverSection).getByText(copy.server.phases.StopUnverified)).toBeTruthy();
		expect(within(serverSection).getByText("The vLLM process exited unexpectedly.")).toBeTruthy();
		const tail = screen.getByTestId("vllm-server-tail") as HTMLDetailsElement;
		expect(tail.open).toBe(false);
		expect(within(tail).getByText("CUDA error: out of memory")).toBeTruthy();
		expect(within(serverSection).getByRole("button", { name: copy.server.stop })).toBeTruthy();
	});

	it("shows the catalog facts, the picker note and downloads a model", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute("get", statusPath, status({ state: "Ready", installed })),
			jsonRoute(
				"post",
				"vllm/models/qwen3.5-9b-nvfp4/download",
				status({
					state: "Ready",
					installed,
					models: [model({ state: "Downloading", downloadedBytes: 2 * 1024 ** 3, totalBytes: 8 * 1024 ** 3 })],
				}),
			),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-qwen3.5-9b-nvfp4");
		expect(within(row).getByText("8.0 GiB download · 13.4 GiB GPU memory · License: Apache-2.0")).toBeTruthy();
		expect(within(row).getByText(copy.models.states.NotDownloaded)).toBeTruthy();
		expect(screen.getByText(copy.models.pickerNote)).toBeTruthy();
		fireEvent.click(within(row).getByRole("button", { name: copy.models.download }));

		expect(await within(row).findByText("2.0 GiB of 8.0 GiB")).toBeTruthy();
		expect(within(row).getByRole("progressbar")).toBeTruthy();
		expect(calls).toEqual(["POST vllm/models/qwen3.5-9b-nvfp4/download"]);
	});

	it("says the license is not stated when the repo declared none", async () => {
		server.use(jsonRoute("get", statusPath, status({ state: "Ready", installed, models: [model({ license: null })] })));
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-qwen3.5-9b-nvfp4");
		expect(within(row).getByText(`8.0 GiB download · 13.4 GiB GPU memory · License: ${copy.custom.noLicense}`)).toBeTruthy();
	});

	it("says which compute capability a model needs and blocks its download on an older GPU", async () => {
		server.use(
			jsonRoute(
				"get",
				statusPath,
				status({ state: "Ready", installed, gpu: { computeCapability: "8.9", memoryTotalMiB: 24564, driverVersion: "590.10" } }),
			),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-qwen3.5-9b-nvfp4");
		expect(within(row).getByText(copy.models.needsComputeCapability.replace("{{capability}}", "12.0"))).toBeTruthy();
		expect((within(row).getByRole("button", { name: copy.models.download }) as HTMLButtonElement).disabled).toBe(true);
	});

	it("verifies a downloaded model and shows each verification badge", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute(
				"get",
				statusPath,
				status({
					state: "Ready",
					installed,
					models: [
						model({ state: "Downloaded" }),
						model({ id: "verified", displayName: "Model B", state: "Downloaded", verified: true, budgetSupported: true }),
						model({ id: "failed", displayName: "Model C", state: "Downloaded", lastFailure: "Step tools: no tool call." }),
					],
				}),
			),
			jsonRoute(
				"post",
				"vllm/models/qwen3.5-9b-nvfp4/verify",
				status({ state: "Ready", installed, models: [model({ state: "Downloaded", verifying: true })] }),
			),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-qwen3.5-9b-nvfp4");
		expect(within(row).getByText(copy.models.notVerified)).toBeTruthy();
		const verified = screen.getByTestId("vllm-model-verified");
		expect(within(verified).getByText(copy.models.verified)).toBeTruthy();
		expect(within(verified).getByText(copy.models.budgetSupported)).toBeTruthy();
		const failed = screen.getByTestId("vllm-model-failed");
		expect(within(failed).getByText(copy.models.verifyFailed)).toBeTruthy();
		expect(within(failed).getByText("Step tools: no tool call.")).toBeTruthy();

		fireEvent.click(within(row).getByRole("button", { name: copy.models.verify }));
		expect(await within(screen.getByTestId("vllm-model-qwen3.5-9b-nvfp4")).findByText(copy.models.verifying)).toBeTruthy();
		expect(calls).toEqual(["POST vllm/models/qwen3.5-9b-nvfp4/verify"]);
	});

	it("deletes a model only after the confirmation and shows a refusal in the node's words", async () => {
		const calls = recordMutations();
		const message = "The model is serving a chat turn; try again when it finishes.";
		server.use(
			jsonRoute("get", statusPath, status({ state: "Ready", installed, models: [model({ state: "Downloaded" })] })),
			domainErrorRoute("delete", "vllm/models/qwen3.5-9b-nvfp4", 409, { reason: "busy", message }),
		);
		renderWithProviders(<VllmRuntimeCard />);

		fireEvent.click(await screen.findByRole("button", { name: copy.models.delete }));
		const dialog = await screen.findByRole("dialog");
		expect(within(dialog).getByText(copy.models.deleteConfirmBody.replace("{{model}}", "Qwen3.5 9B NVFP4"))).toBeTruthy();
		expect(calls).toEqual([]);

		fireEvent.click(within(dialog).getByRole("button", { name: copy.models.deleteConfirm }));
		await waitFor(() => expect(toastMock.error).toHaveBeenCalledWith(message));
		expect(calls).toEqual(["DELETE vllm/models/qwen3.5-9b-nvfp4"]);
	});

	it("shows a model whose files are missing with its hint and a Delete, without Verify", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute("get", statusPath, status({ state: "Ready", installed, models: [model({ state: "Missing" })] })),
			jsonRoute("delete", "vllm/models/qwen3.5-9b-nvfp4", status({ state: "Ready", installed, models: [model()] })),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-qwen3.5-9b-nvfp4");
		expect(within(row).getByText(copy.models.states.Missing)).toBeTruthy();
		expect(within(row).getByText(copy.models.missingHint)).toBeTruthy();
		expect(within(row).queryByRole("button", { name: copy.models.verify })).toBeNull();
		fireEvent.click(within(row).getByRole("button", { name: copy.models.delete }));
		fireEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: copy.models.deleteConfirm }));

		await waitFor(() => expect(calls).toEqual(["DELETE vllm/models/qwen3.5-9b-nvfp4"]));
	});

	it("shows a superseded revision with its hint and a Delete, without Download or Verify", async () => {
		const calls = recordMutations();
		server.use(
			jsonRoute("get", statusPath, status({ state: "Ready", installed, models: [model({ state: "Superseded" })] })),
			jsonRoute(
				"delete",
				"vllm/models/qwen3.5-9b-nvfp4",
				status({ state: "Ready", installed, models: [model({ state: "NotDownloaded" })] }),
			),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-qwen3.5-9b-nvfp4");
		expect(within(row).getByText(copy.models.states.Superseded)).toBeTruthy();
		expect(within(row).getByText(copy.models.supersededHint)).toBeTruthy();
		expect(within(row).queryByRole("button", { name: copy.models.verify })).toBeNull();
		expect(within(row).queryByRole("button", { name: copy.models.download })).toBeNull();
		fireEvent.click(within(row).getByRole("button", { name: copy.models.delete }));
		fireEvent.click(within(await screen.findByRole("dialog")).getByRole("button", { name: copy.models.deleteConfirm }));

		await waitFor(() => expect(calls).toEqual(["DELETE vllm/models/qwen3.5-9b-nvfp4"]));
	});

	it("retries a pending delete from its Deleting row on an unsupported node, after a failed attempt", async () => {
		const calls = recordMutations();
		const path = "vllm/models/qwen3.5-9b-nvfp4";
		const message = "The model's files could not be deleted; the delete finishes at the next start.";
		const unsupported = {
			state: "Unsupported",
			supported: false,
			canInstall: false,
			reason: "No NVIDIA GPU was found.",
			gpu: null,
		};
		server.use(
			jsonRoute("get", statusPath, status({ ...unsupported, models: [model({ state: "Deleting" })] })),
			domainErrorRoute("delete", path, 409, { reason: "failed", message }),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-qwen3.5-9b-nvfp4");
		fireEvent.click(within(row).getByRole("button", { name: copy.models.retryDelete }));
		await waitFor(() => expect(toastMock.error).toHaveBeenCalledWith(message));

		server.use(jsonRoute("delete", path, status({ ...unsupported, models: [model()] })));
		const retry = within(row).getByRole("button", { name: copy.models.retryDelete });
		await waitFor(() => expect((retry as HTMLButtonElement).disabled).toBe(false));
		fireEvent.click(retry);

		await waitFor(() => expect(calls).toEqual([`DELETE ${path}`, `DELETE ${path}`]));
		expect(toastMock.error).toHaveBeenCalledTimes(1);
	});

	it("warns about unrecorded directories and unreadable model records", async () => {
		server.use(
			jsonRoute(
				"get",
				statusPath,
				status({
					state: "Ready",
					installed,
					unrecordedDirectories: ["vllm/RedHatAI--Qwen3.5-9B-NVFP4/abc"],
					modelRecordsError: "vllm-models.json is not valid JSON.",
				}),
			),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const unrecorded = await screen.findByTestId("vllm-unrecorded");
		expect(within(unrecorded).getByText(copy.models.unrecorded)).toBeTruthy();
		// Nodes may share the models directory: the first remedy is the owning node's Delete, never a hand delete.
		expect(copy.models.unrecorded).not.toContain("by hand");
		expect(
			within(unrecorded).getByText(/belong to another node that shares this models directory: use Delete on that node/),
		).toBeTruthy();
		expect(within(unrecorded).getByText("vllm/RedHatAI--Qwen3.5-9B-NVFP4/abc")).toBeTruthy();
		expect(screen.getByText(copy.models.recordsError)).toBeTruthy();
		expect(screen.getByText("vllm-models.json is not valid JSON.")).toBeTruthy();
	});

	it("warns only while a stored connection named xe-vllm hides the managed models", async () => {
		server.use(jsonRoute("get", statusPath, status({ state: "Ready", installed, managedConnectionSuppressed: true })));
		renderWithProviders(<VllmRuntimeCard />);

		expect((await screen.findByTestId("vllm-connection-suppressed")).textContent).toBe(copy.models.connectionSuppressed);
		cleanup();

		server.use(jsonRoute("get", statusPath, status({ state: "Ready", installed })));
		renderWithProviders(<VllmRuntimeCard />);
		await screen.findByTestId("vllm-models");
		expect(screen.queryByTestId("vllm-connection-suppressed")).toBeNull();
	});

	it("shows an added model with its Custom and publisher badges and opens its settings form", async () => {
		const custom = model({
			id: "custom-someone-m-0123abcd",
			displayName: "someone/m",
			state: "Downloaded",
			isCustom: true,
			isTrustedPublisher: false,
			minComputeCapability: "8.0",
			nativeMaxContext: 32768,
		});
		server.use(jsonRoute("get", statusPath, status({ state: "Ready", installed, models: [model(), custom] })));
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-custom-someone-m-0123abcd");
		expect(within(row).getByText(copy.custom.badge)).toBeTruthy();
		expect(within(row).getByText(copy.custom.untrustedPublisher)).toBeTruthy();
		const catalog = screen.getByTestId("vllm-model-qwen3.5-9b-nvfp4");
		expect(within(catalog).queryByText(copy.custom.badge)).toBeNull();
		expect(within(catalog).queryByRole("button", { name: copy.custom.edit })).toBeNull();

		fireEvent.click(within(row).getByRole("button", { name: copy.custom.edit }));
		const dialog = await screen.findByRole("dialog", { name: "Settings of someone/m" });
		expect(within(dialog).getByRole("button", { name: copy.custom.save })).toBeTruthy();
	});

	it("shows an invalid added model's reason with Delete only, and deletes it after the confirmation", async () => {
		const calls = recordMutations();
		const reason = "The saved settings name a parser this version does not know. Delete the model.";
		const invalid = model({ id: "custom-org-m-0123abcd", state: "Invalid", isCustom: true, lastFailure: reason });
		server.use(
			jsonRoute("get", statusPath, status({ state: "Ready", installed, models: [invalid] })),
			jsonRoute("delete", "vllm/models/custom-org-m-0123abcd", status({ state: "Ready", installed, models: [] })),
		);
		renderWithProviders(<VllmRuntimeCard />);

		const row = await screen.findByTestId("vllm-model-custom-org-m-0123abcd");
		expect(within(row).getByText(copy.models.states.Invalid)).toBeTruthy();
		expect(within(row).getByText(reason)).toBeTruthy();
		expect(
			within(row)
				.getAllByRole("button")
				.map((button) => button.textContent),
		).toEqual([copy.models.delete]);

		fireEvent.click(within(row).getByRole("button", { name: copy.models.delete }));
		const dialog = await screen.findByRole("dialog");
		expect(within(dialog).getByText(copy.models.deleteCustomConfirmBody.replace("{{model}}", "Qwen3.5 9B NVFP4"))).toBeTruthy();
		fireEvent.click(within(dialog).getByRole("button", { name: copy.models.deleteConfirm }));
		await waitFor(() => expect(calls).toEqual(["DELETE vllm/models/custom-org-m-0123abcd"]));
	});

	it("opens the add panel from a supported node", async () => {
		server.use(jsonRoute("get", statusPath, status({ state: "Ready", installed })));
		renderWithProviders(<VllmRuntimeCard />);

		fireEvent.click(await screen.findByRole("button", { name: copy.custom.add }));
		const dialog = await screen.findByRole("dialog", { name: copy.custom.add });
		expect(within(dialog).getByRole("textbox", { name: copy.custom.searchLabel })).toBeTruthy();
		expect(within(dialog).getByRole("textbox", { name: copy.custom.pasteLabel })).toBeTruthy();
	});

	it("has the same keys in every locale", () => {
		const keys = (value: unknown, prefix = ""): string[] =>
			typeof value === "object" && value !== null
				? Object.entries(value).flatMap(([key, child]) => keys(child, `${prefix}${key}.`))
				: [prefix];
		expect(keys(de.pages.nodeSettings.vllm)).toEqual(keys(copy));
	});
});
