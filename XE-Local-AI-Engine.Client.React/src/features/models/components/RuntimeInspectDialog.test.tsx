// @vitest-environment jsdom

import { fireEvent, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import type {
	XeLocalAiEngineProvidersAbstractionsRuntimesRuntimeFitVerdict as RuntimeFitVerdict,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeInspectionResponse as RuntimeInspection,
} from "@/core/api/generated";
import { RuntimeInspectDialog } from "@/features/models/components/RuntimeInspectDialog";
import { renderWithProviders } from "@/test/RenderWithProviders";

function inspection(overrides: Partial<RuntimeInspection> = {}): RuntimeInspection {
	return {
		runtimeId: "vllm",
		repo: "someone/m",
		revision: "a".repeat(40),
		license: "apache-2.0",
		isGated: false,
		isTrustedPublisher: false,
		manifestDigest: "b".repeat(64),
		variants: [{ id: "custom-someone-m", label: "NVFP4", sizeBytes: 1_073_741_824, recommended: true, fit: { verdict: "Fits" } }],
		hasProjector: false,
		refusals: [],
		warnings: [],
		detectedCapabilities: ["Tools"],
		...overrides,
	};
}

function renderDialog(report: RuntimeInspection, preferredLabel?: string, requestedRepo = report.repo) {
	const onConfirm = vi.fn();
	renderWithProviders(
		<RuntimeInspectDialog
			opened={true}
			onClose={vi.fn()}
			runtimeName="vLLM"
			repo={requestedRepo}
			inspection={report}
			error={null}
			preferredLabel={preferredLabel}
			isAdding={false}
			onConfirm={onConfirm}
		/>,
	);
	return onConfirm;
}

describe("RuntimeInspectDialog", () => {
	it("adds an unverified publisher's repo only after the operator confirms, with what the inspect reported", () => {
		const onConfirm = renderDialog(inspection());
		const dialog = screen.getByRole("dialog");
		const add = within(dialog).getByRole("button", { name: "Add and download (1.0 GiB)" });
		expect(add).toHaveProperty("disabled", true);

		fireEvent.click(within(dialog).getByRole("checkbox", { name: /I reviewed this repository/ }));
		fireEvent.click(add);

		expect(onConfirm).toHaveBeenCalledWith({
			runtimeId: "vllm",
			repo: "someone/m",
			revision: "a".repeat(40),
			variantId: "custom-someone-m",
			manifestDigest: "b".repeat(64),
			confirmedDownloadBytes: 1_073_741_824,
			includeProjector: undefined,
			confirmUnverifiedPublisher: true,
		});
	});

	// A renamed repo answers under its new owner: the dialog names that repo where the operator confirms it, and the add sends it.
	it("shows and confirms the repository the inspection read, not the name that was requested", () => {
		const onConfirm = renderDialog(inspection({ runtimeId: "llamacpp" }), undefined, "trusted/m");
		const dialog = screen.getByRole("dialog");

		expect(screen.queryByText(/trusted\/m/)).toBeNull();
		expect(screen.getByText("Add someone/m (vLLM)")).toBeTruthy();
		const confirmation = within(dialog).getByRole("checkbox", { name: /I reviewed this repository/ });
		expect(within(dialog).getByText("someone/m").id).toBe(confirmation.getAttribute("aria-describedby"));
		fireEvent.click(confirmation);
		fireEvent.click(within(dialog).getByRole("button", { name: /Add and download/ }));

		expect(onConfirm.mock.calls[0]?.[0]).toMatchObject({ repo: "someone/m", confirmUnverifiedPublisher: true });
	});

	it("shows a refusal and offers no add", () => {
		renderDialog(inspection({ refusals: [{ code: "remote-code", message: "This repo ships remote code." }] }));
		const dialog = screen.getByRole("dialog");

		expect(within(dialog).getByText("This repo ships remote code.")).toBeTruthy();
		expect(within(dialog).getByRole("button", { name: /Add and download/ })).toHaveProperty("disabled", true);
	});

	it("adds a curated repo from its catalog entry", () => {
		const onConfirm = renderDialog(inspection({ catalogModelId: "qwen3.5-9b", isTrustedPublisher: true }));

		fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Add and download" }));

		expect(onConfirm).toHaveBeenCalledWith({ runtimeId: "vllm", catalogModelId: "qwen3.5-9b" });
	});

	// A catalog row opens the inspect step on its tested quant; one that will not fit keeps the recommendation.
	it.each<[string, RuntimeFitVerdict, string]>([
		["Q8_0", "Fits", "q8.gguf"],
		["Q8_0", "WontFit", "q4.gguf"],
	])("preselects the tested quant %s when it %s", (preferred, verdict, expected) => {
		const onConfirm = renderDialog(
			inspection({
				runtimeId: "llamacpp",
				isTrustedPublisher: true,
				manifestDigest: null,
				variants: [
					{ id: "q4.gguf", label: "Q4_K_M", sizeBytes: 100, recommended: true, fit: { verdict: "Fits" } },
					{ id: "q8.gguf", label: "Q8_0", sizeBytes: 200, recommended: false, fit: { verdict } },
				],
			}),
			preferred,
		);

		fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: /Add and download/ }));

		expect(onConfirm.mock.calls[0]?.[0]).toMatchObject({ runtimeId: "llamacpp", variantId: expected });
	});

	// What the GGUF quant picker showed per quant: its quality tier, a Dynamic badge, and a drafter marked as no chat model.
	it("shows each quant's quality tier and marks Dynamic quants and drafters", () => {
		renderDialog(
			inspection({
				runtimeId: "llamacpp",
				isTrustedPublisher: true,
				variants: [
					{ id: "q5.gguf", label: "Q5_K_M", sizeBytes: 300, recommended: true, qualityTier: "SweetSpot" },
					{ id: "ud.gguf", label: "UD-Q4_K_XL", sizeBytes: 200, recommended: false, qualityTier: "Balanced", isDynamic: true },
					{ id: "mtp.gguf", label: "MTP-Q8_0", sizeBytes: 100, recommended: false, isDraft: true },
				],
			}),
		);
		const dialog = screen.getByRole("dialog");

		expect(within(dialog).getByText("Recommended quality")).toBeTruthy();
		expect(within(dialog).getByText("Balanced")).toBeTruthy();
		expect(within(dialog).getAllByText("Dynamic")).toHaveLength(1);
		expect(within(dialog).getAllByText("Draft model")).toHaveLength(1);
		expect(within(dialog).getByText("Speculative-decoding drafter — not a chat model")).toBeTruthy();
	});

	it("never preselects a drafter when nothing is recommended", () => {
		const onConfirm = renderDialog(
			inspection({
				runtimeId: "llamacpp",
				isTrustedPublisher: true,
				variants: [
					{ id: "mtp.gguf", label: "MTP-Q8_0", sizeBytes: 100, recommended: false, isDraft: true },
					{ id: "q4.gguf", label: "Q4_K_M", sizeBytes: 200, recommended: false, qualityTier: "Balanced" },
				],
			}),
		);

		fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: /Add and download/ }));

		expect(onConfirm.mock.calls[0]?.[0]).toMatchObject({ variantId: "q4.gguf" });
	});

	// The server binds the add to the bytes it will transfer: the weights plus the projector, unless that is left out or the pick is a drafter.
	it.each<[string, boolean, number]>([
		["q4.gguf", true, 3_221_225_472],
		["q4.gguf", false, 2_147_483_648],
		["mtp.gguf", true, 536_870_912],
	])("confirms the combined download size for %s with the projector %s", (variantId, keepProjector, expected) => {
		const onConfirm = renderDialog(
			inspection({
				runtimeId: "llamacpp",
				isTrustedPublisher: true,
				hasProjector: true,
				projectorSizeBytes: 1_073_741_824,
				variants: [
					{ id: "q4.gguf", label: "Q4_K_M", sizeBytes: 2_147_483_648, recommended: true },
					{ id: "mtp.gguf", label: "MTP-Q8_0", sizeBytes: 536_870_912, recommended: false, isDraft: true },
				],
			}),
		);
		const dialog = screen.getByRole("dialog");
		fireEvent.click(within(dialog).getByRole("radio", { name: new RegExp(variantId === "q4.gguf" ? "Q4_K_M" : "MTP-Q8_0") }));
		if (!keepProjector) {
			fireEvent.click(within(dialog).getByRole("checkbox", { name: /vision projector/ }));
		}

		fireEvent.click(within(dialog).getByRole("button", { name: /Add and download/ }));

		expect(onConfirm.mock.calls[0]?.[0]).toMatchObject({
			variantId,
			manifestDigest: "b".repeat(64),
			confirmedDownloadBytes: expected,
		});
	});

	it("shows the projector's size beside the projector choice", () => {
		renderDialog(inspection({ hasProjector: true, projectorSizeBytes: 1_073_741_824 }));

		expect(
			within(screen.getByRole("dialog")).getByRole("checkbox", { name: "Include the vision projector (1.0 GiB)" }),
		).toBeTruthy();
	});

	it("explains an unverified publisher on a runtime whose inspect sends no warning of its own, once", () => {
		const gguf = inspection({
			runtimeId: "llamacpp",
			variants: [{ id: "q4.gguf", label: "Q4_K_M", sizeBytes: 1, recommended: true }],
		});
		renderDialog(gguf);

		expect(screen.getByTestId("runtime-inspection-publisher-warning").textContent).toBe(
			"The engine does not know this publisher. Review the repo before downloading; adding it needs an extra confirmation.",
		);
	});

	it("leaves the publisher explanation to the runtime that sends one", () => {
		renderDialog(inspection({ warnings: [{ code: "UntrustedPublisher", message: "The runtime's own words." }] }));

		expect(screen.queryByTestId("runtime-inspection-publisher-warning")).toBeNull();
		expect(screen.getByText("The runtime's own words.")).toBeTruthy();
	});

	it("tells variants with one quant label apart by their file name", () => {
		renderDialog(
			inspection({
				runtimeId: "llamacpp",
				variants: [
					{ id: "m-q8_0.gguf", label: "Q8_0", sizeBytes: 1, recommended: true },
					{ id: "m-bf16_q8_0.gguf", label: "Q8_0", sizeBytes: 1, recommended: false },
					{ id: "m-q4_k_m.gguf", label: "Q4_K_M", sizeBytes: 1, recommended: false },
				],
			}),
		);
		const dialog = screen.getByRole("dialog");

		expect(within(dialog).getByRole("radio", { name: /^Q8_0 \(m-q8_0\.gguf\)/ })).toBeTruthy();
		expect(within(dialog).getByRole("radio", { name: /^Q8_0 \(m-bf16_q8_0\.gguf\)/ })).toBeTruthy();
		expect(within(dialog).getByRole("radio", { name: /^Q4_K_M ·/ })).toBeTruthy();
	});

	it("shows two warnings that share a code, each under its own key", () => {
		const consoleError = vi.spyOn(console, "error").mockImplementation(() => undefined);
		renderDialog(
			inspection({
				isTrustedPublisher: true,
				warnings: [
					{ code: "LicenseReview", message: "First." },
					{ code: "LicenseReview", message: "Second." },
				],
			}),
		);

		expect(screen.getByText("First.")).toBeTruthy();
		expect(screen.getByText("Second.")).toBeTruthy();
		expect(consoleError.mock.calls.flat().join(" ")).not.toMatch(/same key/);
		consoleError.mockRestore();
	});
});
