import { describe, expect, it } from "vitest";

import type {
	XeLocalAiEngineClientEndpointsLocalModelsV1LocalModelResponse as LocalModelWire,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeModelResponse as RuntimeModel,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
} from "@/core/api/generated";
import { toInstalledModelRows } from "@/features/models/models/LocalModelMappers";

// One listed model, mapped without a runtimes listing.
const listedRow = (dto: LocalModelWire) => toInstalledModelRows([dto], [], [])[0];

describe("local model mappers", () => {
	it("maps generated local model items to display labels", () => {
		expect(
			listedRow({
				modelName: "rt:llamacpp/llama3:8b",
				provider: "engine",
				runtimeId: "llamacpp",
				artifactKey: "llama3:8b",
				origin: "imported",
				sizeBytes: 1_073_741_824,
				modifiedAtUtc: Date.UTC(2026, 4, 24),
				family: "llama",
				parameterSize: "8B",
				quantizationLevel: "Q4_0",
				isSelected: true,
				kind: "Chat",
				detectedKind: "Chat",
				capabilities: ["completion", "tools"],
				isReasoningCapable: false,
				isToolCapable: true,
				isOverridden: false,
			}),
		).toEqual({
			modelName: "rt:llamacpp/llama3:8b",
			displayName: "llama3:8b",
			runtimeId: "llamacpp",
			artifactKey: "llama3:8b",
			origin: "imported",
			sizeLabel: "1.0 GiB",
			modifiedDateLabel: "2026-05-24",
			familyLabel: "llama",
			parameterSizeLabel: "8B",
			quantizationLabel: "Q4_0",
			isSelected: true,
			kind: "Chat",
			detectedKind: "Chat",
			capabilities: ["completion", "tools"],
			isOverridden: false,
			offered: true,
			runtime: null,
			// Named before any runtimes listing answered: never the raw id.
			runtimeName: "llama.cpp",
		});
	});

	it("names a model by its display label when the list carries one", () => {
		const entry = {
			modelName: "rt:llamacpp/org/Tiny-GGUF:Q4_K_M",
			provider: "engine",
			runtimeId: "llamacpp",
			isSelected: false,
			kind: "Chat",
			detectedKind: "Chat",
			capabilities: [],
			isReasoningCapable: false,
			isToolCapable: false,
			isOverridden: false,
		};

		expect(listedRow({ ...entry, displayLabel: "Tiny" })?.displayName).toBe("Tiny");
		expect(listedRow({ ...entry, displayLabel: null })?.displayName).toBe("org/Tiny-GGUF:Q4_K_M");
	});

	it("falls back to em-dash labels and Unknown kind for an empty generated item", () => {
		expect(
			listedRow({
				modelName: "",
				provider: "engine",
				isSelected: false,
				kind: "Unknown",
				detectedKind: "Unknown",
				capabilities: [],
				isReasoningCapable: false,
				isToolCapable: false,
				isOverridden: false,
			}),
		).toEqual({
			modelName: "",
			displayName: "",
			runtimeId: null,
			artifactKey: "",
			origin: null,
			sizeLabel: "—",
			modifiedDateLabel: "—",
			familyLabel: "—",
			parameterSizeLabel: "—",
			quantizationLabel: "—",
			isSelected: false,
			kind: "Unknown",
			detectedKind: "Unknown",
			capabilities: [],
			isOverridden: false,
			offered: true,
			runtime: null,
			runtimeName: null,
		});
	});

	// The page lists every runtime's models (a vLLM model too) and never an external endpoint.
	it("lists the models of every runtime and leaves out external endpoints", () => {
		const entry = (provider: string, runtimeId: string | null) => ({
			modelName: "m",
			provider,
			runtimeId,
			isSelected: false,
			kind: "Chat",
			detectedKind: "Chat",
			capabilities: [],
			isReasoningCapable: false,
			isToolCapable: false,
			isOverridden: false,
		});

		expect(listedRow(entry("engine", "llamacpp"))).toBeDefined();
		expect(listedRow(entry("engine", "vllm"))).toBeDefined();
		expect(listedRow(entry("external", null))).toBeUndefined();
	});

	it("joins each listed model with its runtime row and appends the runtime models the list does not offer", () => {
		const runtime = (runtimeId: string, displayName: string, verification: Runtime["verification"]): Runtime => ({
			runtimeId,
			displayName,
			formats: [],
			residency: "FitEstimatedPool",
			requiresTurnLease: false,
			verification,
			canManage: runtimeId === "vllm",
		});
		const runtimeModel = (overrides: Partial<RuntimeModel>): RuntimeModel => ({
			routingModelId: "rt:llamacpp/org/m:Q4_K_M",
			runtimeId: "llamacpp",
			artifactKey: "org/m:Q4_K_M",
			displayName: "org/m:Q4_K_M",
			state: "Downloaded",
			tested: false,
			...overrides,
		});
		const rows = toInstalledModelRows(
			[
				{
					modelName: "rt:llamacpp/org/m:Q4_K_M",
					provider: "engine",
					runtimeId: "llamacpp",
					isSelected: true,
					kind: "Chat",
					detectedKind: "Chat",
					capabilities: [],
					isReasoningCapable: false,
					isToolCapable: false,
					isOverridden: false,
				},
			],
			[
				runtimeModel({
					routingModelId: "rt:vllm/qwen-nvfp4",
					runtimeId: "vllm",
					artifactKey: "qwen-nvfp4",
					displayName: "Qwen NVFP4",
					totalBytes: 1_073_741_824,
					verification: { verified: false, running: false, budgetSupported: false, lastFailure: "Out of memory." },
				}),
				runtimeModel({
					tested: true,
					verification: { verified: true, verifiedAtUtc: "2026-11-30T10:44:46Z", running: false, budgetSupported: true },
				}),
			],
			[runtime("llamacpp", "llama.cpp", "OptionalBadge"), runtime("vllm", "vLLM (managed)", "RequiredBeforeOffer")],
		);

		expect(rows.map((row) => [row.modelName, row.displayName, row.offered, row.isSelected])).toEqual([
			["rt:llamacpp/org/m:Q4_K_M", "org/m:Q4_K_M", true, true],
			["rt:vllm/qwen-nvfp4", "Qwen NVFP4", false, false],
		]);
		expect(rows[0]?.runtime).toEqual({
			state: "Downloaded",
			tested: true,
			verified: true,
			verifying: false,
			verificationRequired: false,
			verifiedAtUtc: "2026-11-30T10:44:46Z",
			budgetSupported: true,
			downloadedBytes: null,
			totalBytes: null,
			lastFailure: null,
		});
		expect(rows.map((row) => row.runtimeName)).toEqual(["llama.cpp", "vLLM (managed)"]);
		expect(rows[1]?.runtime).toMatchObject({
			verified: false,
			verificationRequired: true,
			lastFailure: "Out of memory.",
		});
		expect(rows[1]?.sizeLabel).toBe("1.0 GiB");
	});
});
