// @vitest-environment jsdom

import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import type {
	XeLocalAiEngineClientEndpointsVllmV1VllmCustomModelReportResponse as VllmReport,
	XeLocalAiEngineClientEndpointsVllmV1VllmModelResponse as VllmModel,
	XeLocalAiEngineClientEndpointsVllmV1VllmStatusResponse as VllmStatus,
} from "@/core/api/generated";
import { formatNumber } from "@/core/formatting/NumberFormatting";
import en from "@/locales/en.json";
import { domainErrorRoute, jsonRoute } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { renderWithProviders } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

// The pre-check report and settings form: a refusal leaves nothing to add; a passing report needs the exact download
// size confirmed, and an unknown publisher also the confirmation that names the untrusted-content residual; Add and
// Save send the server exactly what the operator confirmed and show the node's refusal in its own words.

const { toastMock } = vi.hoisted(() => ({
	toastMock: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn(), progress: vi.fn() },
}));

vi.mock("@/core/ui/notifications/Toast", () => ({ toast: toastMock }));

import { VllmCustomModelReport } from "@/features/node-settings/components/VllmCustomModelReport";

const copy = en.pages.nodeSettings.vllm.custom;
const revision = "b".repeat(40);
const downloadBytes = 5_190_000_000;
const residual =
	"This repo's chat template and tokenizer run inside the engine and shape what the model reads and which tools it calls. Add it only if you trust the publisher.";

function report(overrides: Partial<VllmReport> = {}): VllmReport {
	return {
		repoId: "Qwen/Qwen3-4B-FP8",
		revision,
		license: "apache-2.0",
		isGated: false,
		isTrustedPublisher: true,
		isAccepted: true,
		refusals: [],
		warnings: [],
		downloadBytes,
		manifestDigest: "c".repeat(64),
		gpuTotalMiB: 32607,
		model: {
			id: "custom-qwen-qwen3-4b-fp8-0123abcd",
			architecture: "Qwen3ForCausalLM",
			modelType: "qwen3",
			quantization: "fp8",
			minComputeCapability: "8.9",
			nativeMaxContext: 40960,
			maxModelLen: 16384,
			maxNumSeqs: 4,
			gpuMemoryGiB: 9.6,
			toolParser: "hermes",
			reasoningParser: "qwen3",
			capabilities: ["Tools", "Reasoning", "ThinkingSwitch", "ThinkingBudgetCandidate"],
		},
		...overrides,
	};
}

const status = {
	state: "Ready",
	diskFootprint: "",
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
} satisfies VllmStatus;

/** Captures each JSON body sent to `method path`. */
function captureBodies(method: string, path: string): unknown[] {
	const bodies: unknown[] = [];
	server.events.on("request:start", async ({ request }) => {
		if (request.method === method && request.url.endsWith(path)) {
			bodies.push(await request.clone().json());
		}
	});
	return bodies;
}

const addButton = () => screen.getByRole("button", { name: copy.addButton }) as HTMLButtonElement;

const numberField = (name: string) => screen.getByRole("textbox", { name }) as HTMLInputElement;

/** Clears `input`, then types `text` one character at a time, each keystroke building on what the field kept. */
function typeInto(input: HTMLInputElement, text: string): void {
	fireEvent.change(input, { target: { value: "" } });
	for (const character of text) {
		fireEvent.change(input, { target: { value: input.value + character } });
	}
}

/** An added model's row, with tools, as the status lists it. */
function addedModel(overrides: Partial<VllmModel> = {}): VllmModel {
	return {
		id: "custom-org-m-0123abcd",
		displayName: "org/m",
		repo: "org/m",
		revision,
		license: "mit",
		approxDownloadBytes: 1,
		gpuMemoryGiB: 9.6,
		minComputeCapability: "8.0",
		maxModelLen: 16384,
		maxNumSeqs: 2,
		toolParser: "hermes",
		reasoningParser: null,
		capabilities: ["Tools"],
		supportsTools: true,
		supportsVision: false,
		supportsReasoning: false,
		isCustom: true,
		isTrustedPublisher: true,
		nativeMaxContext: 32768,
		state: "Downloaded",
		verified: true,
		verifying: false,
		budgetSupported: false,
		gpuMemoryExplicit: false,
		...overrides,
	};
}

setupMswServer();

describe("VllmCustomModelReport", () => {
	afterEach(() => {
		cleanup();
		server.events.removeAllListeners();
		toastMock.success.mockClear();
	});

	it.each([
		["RemoteCode", "The repo ships Python code (modeling_phi3.py); remote code is never run."],
		["UnsupportedQuantization", "bitsandbytes quantization is not supported."],
		["GatedNoToken", "Add a Hugging Face token in Node Settings and accept the license on the repo page."],
		["TooLarge", "The model does not fit this GPU even at 512 tokens and one sequence."],
	])("shows the %s refusal and offers nothing to add", (code, message) => {
		renderWithProviders(
			<VllmCustomModelReport
				report={report({ isAccepted: false, refusals: [{ code, message }], model: null, manifestDigest: null })}
				onDone={vi.fn()}
			/>,
		);

		expect(screen.getByText(copy.refused)).toBeTruthy();
		expect(screen.getByText(message)).toBeTruthy();
		expect(screen.queryByRole("button", { name: copy.addButton })).toBeNull();
		expect(screen.queryByRole("checkbox")).toBeNull();
	});

	it("shows the facts, the estimate with its caveat and the warnings of a passing report", () => {
		const warning = "The license is not one the node knows; review it on the repo page.";
		renderWithProviders(
			<VllmCustomModelReport report={report({ warnings: [{ code: "LicenseReview", message: warning }] })} onDone={vi.fn()} />,
		);

		expect(screen.getByTestId("vllm-custom-facts").textContent).toBe(
			`Qwen3ForCausalLM · fp8 · compute capability 8.9 or newer · up to ${formatNumber(40960)} tokens · License: apache-2.0`,
		);
		expect(screen.getByTestId("vllm-custom-estimate").textContent).toContain(copy.estimateCaveat);
		expect(screen.getByText(copy.warnings)).toBeTruthy();
		expect(screen.getByText(warning)).toBeTruthy();
	});

	it("marks a known publisher as known and shows the untrusted-content residual only for an unknown one", () => {
		const warnings = [
			{ code: "LicenseReview", message: "Review the license before downloading." },
			{ code: "UntrustedContent", message: residual },
		];
		renderWithProviders(<VllmCustomModelReport report={report({ warnings })} onDone={vi.fn()} />);

		expect(screen.getByText(copy.trustedPublisher)).toBeTruthy();
		expect(screen.queryByText(copy.untrustedPublisher)).toBeNull();
		expect(within(screen.getByTestId("vllm-custom-warnings")).queryByText(residual)).toBeNull();
		expect(screen.getByText("Review the license before downloading.")).toBeTruthy();
		cleanup();

		renderWithProviders(<VllmCustomModelReport report={report({ warnings, isTrustedPublisher: false })} onDone={vi.fn()} />);

		expect(screen.getByText(copy.untrustedPublisher)).toBeTruthy();
		expect(screen.queryByText(copy.trustedPublisher)).toBeNull();
		expect(within(screen.getByTestId("vllm-custom-warnings")).getByText(residual)).toBeTruthy();
	});

	it("shows no warnings box for a known publisher whose only warning is the untrusted-content residual", () => {
		renderWithProviders(
			<VllmCustomModelReport report={report({ warnings: [{ code: "UntrustedContent", message: residual }] })} onDone={vi.fn()} />,
		);

		expect(screen.queryByTestId("vllm-custom-warnings")).toBeNull();
	});

	it("requires the byte confirmation for a known publisher, with no publisher confirmation", () => {
		renderWithProviders(<VllmCustomModelReport report={report()} onDone={vi.fn()} />);

		const bytes = screen.getByRole("checkbox", { name: /Download 4\.8 GiB/ });
		expect(screen.getByText(`Download 4.8 GiB (${formatNumber(downloadBytes)} bytes) to this node.`)).toBeTruthy();
		expect(screen.queryByText(residual)).toBeNull();
		expect(addButton().disabled).toBe(true);
		fireEvent.click(bytes);
		expect(addButton().disabled).toBe(false);
	});

	it("requires the untrusted-content confirmation, which names the residual, for an unknown publisher", () => {
		renderWithProviders(<VllmCustomModelReport report={report({ isTrustedPublisher: false })} onDone={vi.fn()} />);

		expect(copy.confirmUntrusted).toBe(residual);
		fireEvent.click(screen.getByRole("checkbox", { name: /Download 4\.8 GiB/ }));
		expect(addButton().disabled).toBe(true);
		fireEvent.click(screen.getByRole("checkbox", { name: residual }));
		expect(addButton().disabled).toBe(false);
	});

	it("adds with the pinned revision, digest, confirmed bytes and the effective settings", async () => {
		const bodies = captureBodies("POST", "/vllm/custom");
		const onDone = vi.fn();
		server.use(jsonRoute("post", "vllm/custom", { id: "custom-qwen-qwen3-4b-fp8-0123abcd", status }));
		renderWithProviders(<VllmCustomModelReport report={report({ isTrustedPublisher: false })} onDone={onDone} />);

		fireEvent.change(screen.getByRole("textbox", { name: copy.settings.maxModelLen }), { target: { value: "8192" } });
		fireEvent.click(screen.getByRole("switch", { name: copy.settings.thinking }));
		fireEvent.click(screen.getByRole("checkbox", { name: /Download 4\.8 GiB/ }));
		fireEvent.click(screen.getByRole("checkbox", { name: residual }));
		fireEvent.click(addButton());

		await waitFor(() => expect(onDone).toHaveBeenCalledTimes(1));
		expect(bodies).toEqual([
			{
				repoId: "Qwen/Qwen3-4B-FP8",
				revision,
				manifestDigest: "c".repeat(64),
				confirmedDownloadBytes: downloadBytes,
				confirmUnverifiedPublisher: true,
				overrides: {
					maxModelLen: 8192,
					maxNumSeqs: 4,
					gpuMemoryGiB: null,
					toolParser: "hermes",
					reasoningParser: "qwen3",
					capabilities: ["Tools"],
				},
			},
		]);
		expect(toastMock.success).toHaveBeenCalledWith(copy.added);
	});

	it("accepts a context typed digit by digit after the field is cleared", async () => {
		const bodies = captureBodies("POST", "/vllm/custom");
		const onDone = vi.fn();
		server.use(jsonRoute("post", "vllm/custom", { id: "custom-qwen-qwen3-4b-fp8-0123abcd", status }));
		renderWithProviders(<VllmCustomModelReport report={report()} onDone={onDone} />);

		const context = numberField(copy.settings.maxModelLen);
		typeInto(context, "8192");
		expect(context.value).toBe("8192");
		fireEvent.click(screen.getByRole("checkbox", { name: /Download 4\.8 GiB/ }));
		fireEvent.click(addButton());

		await waitFor(() => expect(onDone).toHaveBeenCalledTimes(1));
		expect(bodies).toMatchObject([{ overrides: { maxModelLen: 8192 } }]);
	});

	it.each([
		[copy.settings.maxModelLen, "300", "512"],
		[copy.settings.maxNumSeqs, "0", "1"],
		[copy.settings.gpuMemoryGiB, "0.5", "1"],
	])("never submits %s below its minimum and raises it to the minimum on blur", (name, typed, minimum) => {
		renderWithProviders(<VllmCustomModelReport report={report()} onDone={vi.fn()} />);
		fireEvent.click(screen.getByRole("checkbox", { name: /Download 4\.8 GiB/ }));

		const field = numberField(name);
		typeInto(field, typed);
		expect(field.value).toBe(typed);
		expect(addButton().disabled).toBe(true);
		fireEvent.blur(field);

		expect(field.value).toBe(minimum);
		expect(addButton().disabled).toBe(false);
	});

	it.each([
		["8.", 8],
		["8.5", 8.5],
		["", null],
	])("saves the GPU share typed as %j and blurred as %j", async (typed, sent) => {
		const bodies = captureBodies("PATCH", "/vllm/models/custom-org-m-0123abcd");
		const onDone = vi.fn();
		const model = addedModel();
		server.use(jsonRoute("patch", "vllm/models/custom-org-m-0123abcd", { id: model.id, status }));
		renderWithProviders(<VllmCustomModelReport model={model} gpuTotalMiB={24564} onDone={onDone} />);

		const share = numberField(copy.settings.gpuMemoryGiB);
		typeInto(share, typed);
		fireEvent.blur(share);
		fireEvent.click(screen.getByRole("button", { name: copy.save }));

		await waitFor(() => expect(onDone).toHaveBeenCalledTimes(1));
		expect(bodies).toMatchObject([{ overrides: { gpuMemoryGiB: sent } }]);
	});

	it.each(["-", "40."])("never saves the GPU share typed as %j, which is not a share in range", (typed) => {
		renderWithProviders(<VllmCustomModelReport model={addedModel()} gpuTotalMiB={24564} onDone={vi.fn()} />);

		const share = numberField(copy.settings.gpuMemoryGiB);
		typeInto(share, typed);
		expect(share.value).toBe(typed);

		expect((screen.getByRole("button", { name: copy.save }) as HTMLButtonElement).disabled).toBe(true);
	});

	it.each([
		["refused", "The repo changed since it was checked; check it again."],
		["failed", "This repo is already added."],
	])("shows the node's message for a %s refusal of the add", async (reason, message) => {
		const onDone = vi.fn();
		server.use(domainErrorRoute("post", "vllm/custom", 409, { reason, message }));
		renderWithProviders(<VllmCustomModelReport report={report()} onDone={onDone} />);

		fireEvent.click(screen.getByRole("checkbox", { name: /Download 4\.8 GiB/ }));
		fireEvent.click(addButton());

		expect(await screen.findByText(message)).toBeTruthy();
		expect(onDone).not.toHaveBeenCalled();
	});

	it("edits an added model with PATCH, dropping tools when the tool parser is cleared", async () => {
		const bodies = captureBodies("PATCH", "/vllm/models/custom-org-m-0123abcd");
		const onDone = vi.fn();
		const model = addedModel();
		server.use(jsonRoute("patch", "vllm/models/custom-org-m-0123abcd", { id: model.id, status }));
		renderWithProviders(<VllmCustomModelReport model={model} gpuTotalMiB={24564} onDone={onDone} />);

		expect(screen.queryByRole("checkbox")).toBeNull();
		const select = screen.getByRole("combobox", { name: copy.settings.toolParser });
		fireEvent.click(select);
		const listbox = await waitFor(() => {
			const element = document.getElementById(select.getAttribute("aria-controls") ?? "");
			if (element === null) {
				throw new Error("the dropdown is not open yet");
			}
			return element;
		});
		fireEvent.click(within(listbox).getByRole("option", { name: copy.settings.none, hidden: true }));
		expect((screen.getByRole("switch", { name: copy.settings.tools }) as HTMLInputElement).checked).toBe(false);
		fireEvent.click(screen.getByRole("button", { name: copy.save }));

		await waitFor(() => expect(onDone).toHaveBeenCalledTimes(1));
		expect(bodies).toEqual([
			{
				overrides: {
					maxModelLen: 16384,
					maxNumSeqs: 2,
					gpuMemoryGiB: null,
					toolParser: null,
					reasoningParser: null,
					capabilities: [],
				},
			},
		]);
		expect(toastMock.success).toHaveBeenCalledWith(copy.saved);
	});

	it("leaves an estimated share empty, so a lower context is saved with a fresh estimate", async () => {
		const bodies = captureBodies("PATCH", "/vllm/models/custom-org-m-0123abcd");
		const onDone = vi.fn();
		const model = addedModel({ gpuMemoryGiB: 17.5 });
		server.use(jsonRoute("patch", "vllm/models/custom-org-m-0123abcd", { id: model.id, status }));
		renderWithProviders(<VllmCustomModelReport model={model} gpuTotalMiB={24564} onDone={onDone} />);

		const share = numberField(copy.settings.gpuMemoryGiB);
		expect(share.value).toBe("");
		expect(share.placeholder).toBe("Estimate: 17.5 GiB");
		typeInto(numberField(copy.settings.maxModelLen), "8192");
		fireEvent.click(screen.getByRole("button", { name: copy.save }));

		await waitFor(() => expect(onDone).toHaveBeenCalledTimes(1));
		expect(bodies).toMatchObject([{ overrides: { maxModelLen: 8192, gpuMemoryGiB: null } }]);
	});

	it("keeps an explicit share below the estimate when an edit is saved unchanged", async () => {
		const bodies = captureBodies("PATCH", "/vllm/models/custom-org-m-0123abcd");
		const onDone = vi.fn();
		const model = addedModel({ gpuMemoryGiB: 7.5, gpuMemoryExplicit: true });
		server.use(jsonRoute("patch", "vllm/models/custom-org-m-0123abcd", { id: model.id, status }));
		renderWithProviders(<VllmCustomModelReport model={model} gpuTotalMiB={24564} onDone={onDone} />);

		expect((screen.getByRole("textbox", { name: copy.settings.gpuMemoryGiB }) as HTMLInputElement).value).toBe("7.5");
		fireEvent.click(screen.getByRole("button", { name: copy.save }));

		await waitFor(() => expect(onDone).toHaveBeenCalledTimes(1));
		expect(bodies).toEqual([
			{
				overrides: {
					maxModelLen: 16384,
					maxNumSeqs: 2,
					gpuMemoryGiB: 7.5,
					toolParser: "hermes",
					reasoningParser: null,
					capabilities: ["Tools"],
				},
			},
		]);
	});
});
