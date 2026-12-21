// @vitest-environment jsdom

import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type {
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeSetupResponse as RuntimeSetup,
} from "@/core/api/generated";
import de from "@/locales/de.json";
import en from "@/locales/en.json";
import { domainErrorRoute, jsonRoute, problemDetailsRoute } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { renderWithProviders } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

// The runtime cards: one per runtime the node lists. A runtime the node does not manage (llama.cpp) shows its state
// and no action; a managed one (vLLM) shows prerequisites, the install flow, its server with a Stop that confirms
// before interrupting a busy server, and removal behind a confirmation. Each action posts the runtime action route.

const { toastMock } = vi.hoisted(() => ({
	toastMock: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn(), progress: vi.fn() },
}));

vi.mock("@/core/ui/notifications/Toast", () => ({ toast: toastMock }));

import { RuntimeCards } from "@/features/node-settings/components/RuntimeCard";

const copy = en.pages.nodeSettings.runtimeCards;

function setup(overrides: Partial<RuntimeSetup> = {}): RuntimeSetup {
	return {
		state: "Ready",
		reason: null,
		diskFootprint: "About 19 GB.",
		supported: true,
		canInstall: true,
		prerequisites: [{ key: "platform", satisfied: true, detail: "Linux x64." }],
		install: { phase: "Idle", isRunning: false, logLines: [] },
		installedVersion: "0.34.0",
		installedComponents: [{ name: "torch", version: "2.14.0" }],
		mismatches: [],
		probeIndeterminate: false,
		server: { phase: "Stopped", leases: 0 },
		...overrides,
	};
}

function vllm(overrides: Partial<RuntimeSetup> = {}): Runtime {
	return {
		runtimeId: "vllm",
		displayName: "vLLM",
		formats: ["Safetensors"],
		residency: "FixedFootprintTenant",
		requiresTurnLease: true,
		verification: "RequiredBeforeOffer",
		canManage: true,
		setup: setup(overrides),
	};
}

const llama: Runtime = {
	runtimeId: "llamacpp",
	displayName: "llama.cpp",
	formats: ["Gguf"],
	residency: "FitEstimatedPool",
	requiresTurnLease: false,
	verification: "OptionalBadge",
	canManage: false,
	setup: setup({ installedVersion: "b9000", installedComponents: [], prerequisites: [], variant: "Cuda", server: null }),
};

function list(...runtimes: Runtime[]) {
	return jsonRoute("get", "runtimes", { runtimes });
}

// The node's 409 refusal of a runtime action: a problem body whose `outcome` extension names the refusal.
function refusal(action: string, detail: string) {
	return domainErrorRoute("post", `runtimes/vllm/${action}`, 409, { title: "Conflict", status: 409, detail, outcome: "Busy" });
}

/** Records every non-GET request as "METHOD path?query", so a test asserts exactly which action the card issued. */
function recordActions(): readonly string[] {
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

describe("RuntimeCards", () => {
	beforeEach(() => {
		toastMock.error.mockClear();
	});

	afterEach(() => {
		cleanup();
		server.events.removeAllListeners();
	});

	it("shows an unmanaged runtime's state and version with no action, and a managed one's version and server", async () => {
		server.use(list(llama, vllm({ server: { phase: "Ready", leases: 2, routingModelId: "rt:vllm/qwen3-8b" } })));
		renderWithProviders(<RuntimeCards />);

		const llamaCard = await screen.findByTestId("runtime-card-llamacpp");
		expect(within(llamaCard).getByText("llama.cpp")).toBeTruthy();
		expect(within(llamaCard).getByTestId("runtime-state-llamacpp").textContent).toBe(copy.states.Ready);
		expect(within(llamaCard).getByTestId("runtime-installed-llamacpp").textContent).toBe("b9000 · Cuda");
		expect(within(llamaCard).queryAllByRole("button")).toHaveLength(0);
		expect(within(llamaCard).queryByText(copy.modelsNote)).toBeNull();

		const vllmCard = screen.getByTestId("runtime-card-vllm");
		expect(within(vllmCard).getByTestId("runtime-installed-vllm").textContent).toBe("0.34.0 · torch 2.14.0");
		expect(within(vllmCard).getByText("Serving qwen3-8b · 2 active turns")).toBeTruthy();
		expect(within(vllmCard).getByText(copy.modelsNote)).toBeTruthy();
	});

	it("names the Strata model, preserves the stop action and separates the installed size from free space", async () => {
		const runtime: Runtime = {
			...vllm(),
			runtimeId: "strata",
			displayName: "Strata",
			formats: ["Gguf"],
			residency: "ExclusiveDevice",
			setup: setup({ installedVersion: null, installedComponents: [], state: "NotInstalled", diskFootprint: "2.11 GiB" }),
		};
		server.use(list(runtime));
		const view = renderWithProviders(<RuntimeCards />);
		const card = within(await screen.findByTestId("runtime-card-strata"));
		expect(card.getByText("Installed size 2.11 GiB")).toBeTruthy();
		expect(card.getByText(copy.strataNote)).toBeTruthy();
		view.unmount();
		server.use(
			list({
				...runtime,
				setup: setup({
					installedVersion: "0.2.35",
					installedComponents: [],
					server: { phase: "Ready", leases: 1, modelDisplayName: "Qwen4 35B", routingModelId: "rt:strata/key" },
				}),
			}),
		);
		renderWithProviders(<RuntimeCards />);
		const active = within(await screen.findByTestId("runtime-card-strata"));
		expect(active.getByText("Serving Qwen4 35B · 1 active turn")).toBeTruthy();
		expect(active.getByRole("button", { name: "Stop" })).toBeTruthy();
	});

	it("shows an unsupported runtime's reason and failed prerequisites with no action", async () => {
		const reason = "This node has more than one NVIDIA GPU.";
		server.use(
			list(
				vllm({
					state: "Unsupported",
					supported: false,
					canInstall: false,
					reason,
					installedVersion: null,
					prerequisites: [{ key: "nvidia-gpu", satisfied: false, detail: "2 NVIDIA GPUs found." }],
				}),
			),
		);
		renderWithProviders(<RuntimeCards />);

		const unsupported = await screen.findByTestId("runtime-unsupported-vllm");
		expect(within(unsupported).getByText(reason)).toBeTruthy();
		const card = screen.getByTestId("runtime-card-vllm");
		expect(within(card).getByText(copy.prerequisites["nvidia-gpu"])).toBeTruthy();
		expect(within(card).queryByRole("button", { name: copy.install })).toBeNull();
		expect(within(card).queryByTestId("runtime-server-vllm")).toBeNull();
	});

	it("installs a runtime that is not installed and shows the state the node answered with", async () => {
		const calls = recordActions();
		server.use(
			list(vllm({ state: "NotInstalled", installedVersion: null, installedComponents: [], server: null })),
			jsonRoute(
				"post",
				"runtimes/vllm/install",
				vllm({
					state: "Installing",
					installedVersion: null,
					server: null,
					install: { phase: "InstallingPackages", isRunning: true, logLines: ["Resolved 120 packages"] },
				}),
			),
		);
		renderWithProviders(<RuntimeCards />);

		expect(await screen.findByText("Disk space needed: About 19 GB.")).toBeTruthy();
		fireEvent.click(screen.getByRole("button", { name: copy.install }));

		expect((await screen.findByTestId("runtime-install-phase-vllm")).textContent).toBe(copy.phases.InstallingPackages);
		expect(screen.getByText("Resolved 120 packages")).toBeTruthy();
		expect(screen.getByRole("button", { name: copy.cancel })).toBeTruthy();
		expect(calls).toEqual(["POST runtimes/vllm/install"]);
	});

	it("stops an idle server at once and asks before interrupting a busy one", async () => {
		const calls = recordActions();
		server.use(
			list(vllm({ server: { phase: "Ready", leases: 0, routingModelId: "rt:vllm/a" } })),
			jsonRoute("post", "runtimes/vllm/stop", vllm()),
		);
		renderWithProviders(<RuntimeCards />);

		fireEvent.click(await screen.findByRole("button", { name: copy.server.stop }));
		await waitFor(() => expect(calls).toEqual(["POST runtimes/vllm/stop?force=false"]));
		expect(screen.queryByTestId("runtime-confirm-vllm")).toBeNull();
	});

	it("confirms before force-stopping a server that holds a turn", async () => {
		const calls = recordActions();
		server.use(
			list(vllm({ server: { phase: "Ready", leases: 1, routingModelId: "rt:vllm/a" } })),
			jsonRoute("post", "runtimes/vllm/stop", vllm()),
		);
		renderWithProviders(<RuntimeCards />);

		fireEvent.click(await screen.findByRole("button", { name: copy.server.stop }));
		const dialog = await screen.findByTestId("runtime-confirm-vllm");
		expect(within(dialog).getByText(copy.server.forceStopConfirmBody.replace("{{runtime}}", "vLLM"))).toBeTruthy();
		expect(calls).toEqual([]);
		fireEvent.click(within(dialog).getByRole("button", { name: copy.server.forceStopConfirm }));
		await waitFor(() => expect(calls).toEqual(["POST runtimes/vllm/stop?force=true"]));
	});

	it("asks to interrupt when the node refuses a stop because a turn started meanwhile", async () => {
		const calls = recordActions();
		server.use(
			list(vllm({ server: { phase: "Ready", leases: 0, routingModelId: "rt:vllm/a" } })),
			refusal("stop", "Confirm to interrupt."),
		);
		renderWithProviders(<RuntimeCards />);

		fireEvent.click(await screen.findByRole("button", { name: copy.server.stop }));
		expect(await screen.findByTestId("runtime-confirm-vllm")).toBeTruthy();
		expect(calls).toEqual(["POST runtimes/vllm/stop?force=false"]);
		expect(toastMock.error).not.toHaveBeenCalled();
	});

	it("removes a runtime only after the confirmation and shows a refusal in the node's words", async () => {
		const calls = recordActions();
		server.use(list(vllm()), refusal("remove", "The server is busy."));
		renderWithProviders(<RuntimeCards />);

		fireEvent.click(await screen.findByRole("button", { name: copy.remove }));
		const dialog = await screen.findByTestId("runtime-confirm-vllm");
		expect(calls).toEqual([]);
		fireEvent.click(within(dialog).getByRole("button", { name: copy.removeConfirm }));
		await waitFor(() => expect(toastMock.error).toHaveBeenCalledWith("The server is busy."));
		expect(calls).toEqual(["POST runtimes/vllm/remove"]);
	});

	it("names a failed listing in its own words", async () => {
		server.use(problemDetailsRoute("get", "runtimes", 500, { detail: "The runtime registry failed." }));
		renderWithProviders(<RuntimeCards />);

		expect(await screen.findByText("The runtime registry failed.")).toBeTruthy();
	});

	it("has every runtime card string in German too", () => {
		const keys = (value: object, prefix = ""): string[] =>
			Object.entries(value).flatMap(([key, child]) =>
				typeof child === "object" && child !== null ? keys(child, `${prefix}${key}.`) : [`${prefix}${key}`],
			);
		expect(keys(de.pages.nodeSettings.runtimeCards)).toEqual(keys(copy));
	});
});
