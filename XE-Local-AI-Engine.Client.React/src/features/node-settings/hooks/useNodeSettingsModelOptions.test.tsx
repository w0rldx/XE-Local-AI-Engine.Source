// @vitest-environment jsdom

// The settings pickers send routing ids for keep-warm, fast, background and embedding models, but no picker shows the
// `rt:` scheme: each labels its options as the draft and reranker pickers do, by artifact key.

import { QueryClient } from "@tanstack/react-query";
import { renderHook, waitFor } from "@testing-library/react";
import { describe, expect, it } from "vitest";

import {
	getNodeSettingsOptions,
	listGraphWorkflowDefinitionsOptions,
	listLocalModelsOptions,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { useNodeSettingsModelOptions } from "@/features/node-settings/hooks/useNodeSettingsModelOptions";
import { nodeSettingsFieldDefaults, toNodeSettingsFieldsForm } from "@/features/node-settings/models/NodeSettingsFieldsModel";
import { jsonRoute } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { createProvidersWrapper } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

setupMswServer();

function item(artifactKey: string, kind: string) {
	return {
		modelName: `rt:llamacpp/${artifactKey}`,
		provider: "engine",
		runtimeId: "llamacpp",
		artifactKey,
		isSelected: false,
		kind,
		detectedKind: kind,
		capabilities: [],
		isReasoningCapable: false,
		isToolCapable: false,
		isOverridden: false,
	};
}

describe("useNodeSettingsModelOptions", () => {
	it("labels the keep-warm, fast, background and embedding options without the rt: scheme", async () => {
		server.use(
			jsonRoute("get", "models", { items: [item("org/Chat-GGUF:Q4_K_M", "Chat"), item("org/Embed-GGUF:Q8_0", "Embedding")] }),
			jsonRoute("get", "graph-workflows/definitions", { definitions: [] }),
			jsonRoute("get", "node-settings", {}),
		);
		const { wrapper } = createProvidersWrapper();
		const form = {
			...nodeSettingsFieldDefaults,
			keepModelWarmEnabled: true,
			keepModelWarmModelName: "rt:llamacpp/org/Gone:Q4_K_M",
		};

		const { result } = renderHook(() => useNodeSettingsModelOptions(form, {}), { wrapper });

		await waitFor(() => expect(result.current.embeddingModelOptions).toHaveLength(1));
		expect(result.current.embeddingModelOptions).toEqual([
			{ value: "rt:llamacpp/org/Embed-GGUF:Q8_0", label: "org/Embed-GGUF:Q8_0" },
		]);
		for (const options of [result.current.autoEffortFastModelOptions, result.current.backgroundModelOptions]) {
			expect(options).toEqual([{ value: "rt:llamacpp/org/Chat-GGUF:Q4_K_M", label: "org/Chat-GGUF:Q4_K_M" }]);
		}
		expect(result.current.keepWarmModelOptions.map((option) => option.label)).toEqual([
			"org/Chat-GGUF:Q4_K_M",
			"org/Gone:Q4_K_M (not installed)",
		]);
	});
});

const LLAMA_MODEL = "rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M";
const VLLM_MODEL = "rt:vllm/qwen3.5-9b-nvfp4";

// The installed models answer from the cache, so the hook never reaches the network.
function renderOptions(
	keepModelWarmModelName: string,
	staleModelSettings: ReadonlyArray<{ field: string; value: string; suggestion?: string | null }> = [],
) {
	const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Number.POSITIVE_INFINITY } } });
	queryClient.setQueryData(listLocalModelsOptions().queryKey, {
		items: [
			{
				modelName: LLAMA_MODEL,
				provider: "engine",
				runtimeId: "llamacpp",
				artifactKey: "unsloth/Qwen3.5-9B-GGUF:Q4_K_M",
				kind: "Chat",
			},
		],
	} as never);
	queryClient.setQueryData(listGraphWorkflowDefinitionsOptions().queryKey, { definitions: [] } as never);
	queryClient.setQueryData(getNodeSettingsOptions().queryKey, { staleModelSettings } as never);
	const { wrapper } = createProvidersWrapper({ queryClient });
	const form = { ...toNodeSettingsFieldsForm(undefined), keepModelWarmEnabled: true, keepModelWarmModelName };
	return renderHook(() => useNodeSettingsModelOptions(form, {}), { wrapper }).result.current;
}

describe("useNodeSettingsModelOptions keep-warm", () => {
	it("marks a stored keep-warm on another runtime without blocking the save", () => {
		const options = renderOptions(VLLM_MODEL);

		expect(options.keepWarmModelUnavailable).toBe(false);
		expect(options.visibleErrors["keepModelWarmModelName"]).toBe("keepWarmLlamaCppOnly");
		expect(options.keepWarmModelOptions.map((option) => option.value)).toEqual([LLAMA_MODEL, VLLM_MODEL]);
	});

	// A bare Azure deployment or Codex model has no runtime: only a llama.cpp routing id is checked against the installed list.
	it.each(["gpt-4o", "gpt-5.6-luna", "ext:conn/model"])("marks a stored keep-warm %s without blocking the save", (stored) => {
		const options = renderOptions(stored);

		expect(options.keepWarmModelUnavailable).toBe(false);
		expect(options.visibleErrors["keepModelWarmModelName"]).toBe("keepWarmLlamaCppOnly");
		expect(options.keepWarmModelOptions.map((option) => option.value)).toEqual([LLAMA_MODEL, stored]);
	});

	// The server flags a bare llama.cpp key stale; the page's re-select notice names it, so the field neither calls it
	// "llama.cpp only" nor blocks the save as not installed.
	it("leaves a stale bare llama.cpp key to the page's re-select notice", () => {
		const options = renderOptions("unsloth/Qwen3.5-9B-GGUF:Q4_K_M", [
			{ field: "keepModelWarmModelName", value: "unsloth/Qwen3.5-9B-GGUF:Q4_K_M", suggestion: LLAMA_MODEL },
		]);

		expect(options.keepWarmModelUnavailable).toBe(false);
		expect(options.visibleErrors["keepModelWarmModelName"]).toBeUndefined();
		expect(options.keepWarmModelOptions.map((option) => option.value)).toEqual([LLAMA_MODEL, "unsloth/Qwen3.5-9B-GGUF:Q4_K_M"]);
	});

	it("keeps the llama.cpp-only marker when the stale entry names another field", () => {
		const options = renderOptions("gpt-4o", [{ field: "defaultModelName", value: "gpt-4o", suggestion: null }]);

		expect(options.visibleErrors["keepModelWarmModelName"]).toBe("keepWarmLlamaCppOnly");
	});

	it("marks nothing when no keep-warm model is stored", () => {
		const options = renderOptions("");

		expect(options.keepWarmModelUnavailable).toBe(false);
		expect(options.visibleErrors["keepModelWarmModelName"]).toBeUndefined();
		expect(options.keepWarmModelOptions.map((option) => option.value)).toEqual([LLAMA_MODEL]);
	});

	it("still blocks a llama.cpp keep-warm that is no longer installed", () => {
		const options = renderOptions("rt:llamacpp/deleted-model");

		expect(options.keepWarmModelUnavailable).toBe(true);
		expect(options.visibleErrors["keepModelWarmModelName"]).toBe("unavailableKeepWarmModel");
	});

	it("leaves an installed llama.cpp keep-warm unmarked", () => {
		const options = renderOptions(LLAMA_MODEL);

		expect(options.keepWarmModelUnavailable).toBe(false);
		expect(options.visibleErrors["keepModelWarmModelName"]).toBeUndefined();
	});
});
