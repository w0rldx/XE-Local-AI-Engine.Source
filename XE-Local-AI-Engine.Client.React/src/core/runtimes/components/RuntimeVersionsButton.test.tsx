// @vitest-environment jsdom

import { onlineManager } from "@tanstack/react-query";
import { cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import { http, HttpResponse } from "msw";
import { afterEach, describe, it, expect, vi } from "vitest";

import type {
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeVersionListResponse as Versions,
} from "@/core/api/generated";
import { listRuntimeModelsQueryKey, listRuntimesQueryKey } from "@/core/api/generated/@tanstack/react-query.gen";
import { RuntimeVersionsButton } from "@/core/runtimes/components/RuntimeVersionsButton";
import { ConfirmContext } from "@/core/ui/context/ConfirmContext";
import en from "@/locales/en.json";
import { jsonRoute, localApiPath, problemDetailsRoute } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { renderWithProviders } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

setupMswServer();
afterEach(cleanup);

const copy = en.pages.nodeSettings.runtimeVersions;
const runtime: Runtime = {
	runtimeId: "vllm",
	displayName: "vLLM",
	formats: ["Safetensors"],
	residency: "FixedFootprintTenant",
	requiresTurnLease: true,
	verification: "RequiredBeforeOffer",
	canManage: true,
	hasVersions: true,
};
const inventory = {
	generation: 7,
	activeId: "current",
	previousId: "saved",
	recommendedId: "current",
	latestStable: "0.36.0",
	canImport: false,
	retainedBytes: 1024,
	choices: [
		{
			id: "current",
			source: "XE signed",
			version: "0.35.0 (r1)",
			installed: true,
			installationVerified: true,
			components: [{ name: "torch", version: "2.14.0+cu132" }],
		},
		{ id: "saved", source: "XE", version: "0.34.0", installed: true, installationVerified: true, components: [] },
		{ id: "new", source: "XE signed", version: "0.35.0 (r2)", installed: false, downloadBytes: 1024, components: [] },
	],
} satisfies Versions;
const path = "runtimes/vllm/versions";
function open(versions: Versions = inventory, accept = true, selected = runtime) {
	const confirm = vi.fn().mockResolvedValue(accept);
	server.use(jsonRoute("get", path, versions));
	const { queryClient } = renderWithProviders(
		<ConfirmContext value={{ confirm }}>
			<RuntimeVersionsButton runtimes={[selected]} />
		</ConfirmContext>,
	);
	fireEvent.click(screen.getByRole("button", { name: "Manage vLLM versions" }));
	return { confirm, queryClient };
}

describe("runtime versions", () => {
	it("keeps unavailable management off the page", () => {
		renderWithProviders(<RuntimeVersionsButton runtimes={[{ ...runtime, hasVersions: false }]} />);
		expect(screen.queryByRole("button")).toBeNull();
	});
	it("shows the serving combination and pending release without offering an unqualified version or unsigned import", async () => {
		open();
		expect(await screen.findByText(copy.pending)).toBeTruthy();
		expect(screen.getByText(copy.noKey)).toBeTruthy();
		expect(screen.getByText(/2.14.0\+cu132/)).toBeTruthy();
		expect(screen.queryByRole("button", { name: /0.36.0/ })).toBeNull();
		expect(screen.queryByRole("button", { name: copy.import })).toBeNull();
	});
	it("sends the displayed generation on rollback and updates runtime and model queries", async () => {
		const body = vi.fn();
		server.use(
			http.post(localApiPath(`${path}/select`), async ({ request }) => {
				body(await request.json());
				return HttpResponse.json({ ...inventory, generation: 8, activeId: "saved", previousId: "current" });
			}),
		);
		const { queryClient } = open();
		const invalidate = vi.spyOn(queryClient, "invalidateQueries");
		fireEvent.click(await screen.findByRole("button", { name: "Roll back to 0.34.0" }));
		await waitFor(() => expect(body).toHaveBeenCalledWith({ versionId: "saved", expectedGeneration: 7, allowDownload: false }));
		await waitFor(() => expect(invalidate).toHaveBeenCalledWith({ queryKey: listRuntimesQueryKey() }));
		expect(invalidate).toHaveBeenCalledWith({ queryKey: listRuntimeModelsQueryKey() });
	});
	it("sends a local selection immediately when the browser reports no internet connection", async () => {
		onlineManager.setOnline(false);
		try {
			const switched = { ...inventory, generation: 8, activeId: "saved", previousId: "current" };
			server.use(jsonRoute("post", `${path}/select`, switched));
			open();
			fireEvent.click(await screen.findByRole("button", { name: "Roll back to 0.34.0" }));
			expect(await screen.findByText("Selection saved for 0.34.0.")).toBeTruthy();
		} finally {
			onlineManager.setOnline(true);
		}
	});
	it("leaves a declined download untouched", async () => {
		const { confirm } = open(inventory, false);
		fireEvent.click(await screen.findByRole("button", { name: "Install and activate 0.35.0 (r2)" }));
		expect(confirm).toHaveBeenCalledWith(expect.objectContaining({ description: expect.stringContaining("Allow downloads") }));
		expect(screen.queryByText(copy.updating)).toBeNull();
	});
	it("never retries a stale offline selection as a download", async () => {
		const calls: unknown[] = [];
		const { confirm } = open();
		server.use(
			http.post(localApiPath(`${path}/select`), async ({ request }) => {
				calls.push(await request.json());
				return HttpResponse.json(
					{ status: 409, detail: "Refresh your inventory." },
					{ status: 409, headers: { "Content-Type": "application/problem+json" } },
				);
			}),
		);
		fireEvent.click(await screen.findByRole("checkbox", { name: copy.offline }));
		fireEvent.click(screen.getByRole("button", { name: "Install and activate 0.35.0 (r2)" }));
		expect(await screen.findByText("Refresh your inventory.")).toBeTruthy();
		expect(calls).toEqual([{ versionId: "new", expectedGeneration: 7, allowDownload: false }]);
		expect(confirm).toHaveBeenCalledOnce();
	});
	it("keeps cancellation reachable while the selection request owns the dialog", async () => {
		const { confirm } = open();
		const aborted = vi.fn();
		server.use(
			http.post(localApiPath(`${path}/select`), async ({ request }) => {
				await new Promise<void>((resolve) => {
					request.signal.addEventListener(
						"abort",
						() => {
							aborted();
							resolve();
						},
						{ once: true },
					);
				});
				return HttpResponse.json(inventory);
			}),
		);
		fireEvent.click(await screen.findByRole("button", { name: "Roll back to 0.34.0" }));
		const cancel = await screen.findByRole("button", { name: copy.cancelSelection });
		expect(screen.queryByRole("button", { name: "Close" })).toBeNull();
		fireEvent.keyDown(cancel, { key: "Escape" });
		expect(screen.getByRole("dialog")).toBeTruthy();
		if (document.activeElement instanceof HTMLElement) {
			document.activeElement.blur();
		}
		const first = confirm.mock.calls[0];
		if (!first) {
			throw new Error("Missing version confirmation");
		}
		first[0].onClosed();
		expect(document.activeElement).toBe(screen.getByText(copy.shared));
		fireEvent.click(cancel);
		await waitFor(() => expect(aborted).toHaveBeenCalledOnce());
		expect(await screen.findByText(copy.cancelRequested)).toBeTruthy();
		await waitFor(() => expect(screen.queryByText(copy.updating)).toBeNull());
		expect(screen.queryByRole("alert")).toBeNull();
	});
	it("keeps a damaged previous installation distinct from a verified rollback", async () => {
		const { confirm } = open(
			{
				...inventory,
				choices: inventory.choices.map((choice) => (choice.id === "saved" ? { ...choice, installationVerified: false } : choice)),
			},
			false,
		);
		fireEvent.click(await screen.findByRole("checkbox", { name: copy.offline }));
		fireEvent.click(screen.getByRole("button", { name: "Reinstall and verify 0.34.0" }));
		expect(screen.queryByRole("button", { name: "Roll back to 0.34.0" })).toBeNull();
		expect(confirm).toHaveBeenCalledWith(expect.objectContaining({ description: expect.stringContaining("Use 0.34.0") }));
	});
	it("explains a blocked release", async () => {
		open({
			...inventory,
			choices: inventory.choices
				.filter((choice) => choice.id === "saved")
				.map((choice) => ({ ...choice, blockedReason: "GPU is busy." })),
		});
		expect(await screen.findByText("GPU is busy.")).toBeTruthy();
		expect((screen.getByRole("button", { name: "Roll back to 0.34.0" }) as HTMLButtonElement).disabled).toBe(true);
	});
	it("announces broken policy without claiming the release key is absent", async () => {
		const notice = "Restore the last trusted state.";
		open({ ...inventory, notice });
		expect((await screen.findByRole("alert")).textContent).toBe(notice);
		expect(screen.queryByText(copy.noKey)).toBeNull();
	});
	it.each([0, 1])("guards Stop during preparation when the active server has %i requests", async (leases) => {
		open(inventory, true, {
			...runtime,
			setup: {
				state: "Installing",
				supported: true,
				canInstall: true,
				diskFootprint: "19 GB",
				prerequisites: [],
				installedComponents: [],
				mismatches: [],
				probeIndeterminate: false,
				install: { phase: "InstallingPackages", isRunning: true, logLines: [] },
				server: { phase: "Ready", leases },
			},
		});
		const stop = await screen.findByRole("button", { name: en.pages.nodeSettings.runtimeCards.server.stop });
		expect((stop as HTMLButtonElement).disabled).toBe(leases > 0);
		expect(screen.getByText(leases ? copy.inUse : copy.stopping)).toBeTruthy();
	});
	it("lets the operator stop waiting for an import without promising that the node rolled it back", async () => {
		open({ ...inventory, canImport: true });
		const started = vi.fn();
		server.use(
			http.post(localApiPath(`${path}/import`), async ({ request }) => {
				started();
				await new Promise<void>((resolve) => request.signal.addEventListener("abort", () => resolve(), { once: true }));
				return HttpResponse.json(inventory);
			}),
		);
		const button = await screen.findByRole("button", { name: copy.import });
		const input = button.parentElement?.querySelector("input[type=file]");
		if (!input) {
			throw new Error("Missing file input");
		}
		const file = new File(["{}"], "pending.json");
		Object.defineProperty(file, "text", { value: async () => "{}" });
		fireEvent.change(input, { target: { files: [file] } });
		await waitFor(() => expect(started).toHaveBeenCalledOnce());
		expect(screen.queryByRole("button", { name: "Close" })).toBeNull();
		fireEvent.click(screen.getByRole("button", { name: copy.stopWaiting }));
		expect(await screen.findByText(copy.waitStopped)).toBeTruthy();
		expect(screen.getByRole("button", { name: "Close" })).toBeTruthy();
	});
	it("validates file size before confirmation and allows another selection of a refused file", async () => {
		const { confirm } = open({ ...inventory, canImport: true });
		server.use(problemDetailsRoute("post", `${path}/import`, 409, { detail: "Invalid signature." }));
		const button = await screen.findByRole("button", { name: copy.import });
		const input = button.parentElement?.querySelector("input[type=file]");
		if (!input) {
			throw new Error("Missing file input");
		}
		fireEvent.change(input, { target: { files: [new File([], "empty.json")] } });
		expect(await screen.findByText(copy.invalidFile)).toBeTruthy();
		expect(confirm).not.toHaveBeenCalled();
		const file = new File(["{}"], "candidate.json");
		Object.defineProperty(file, "text", { value: async () => "{}" });
		fireEvent.change(input, { target: { files: [file] } });
		expect(await screen.findByText("Invalid signature.")).toBeTruthy();
		expect(confirm).toHaveBeenCalledOnce();
		fireEvent.change(input, { target: { files: [file] } });
		await waitFor(() => expect(confirm).toHaveBeenCalledTimes(2));
		expect(await screen.findByText("Invalid signature.")).toBeTruthy();
	});
});
