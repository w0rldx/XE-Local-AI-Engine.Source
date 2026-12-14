// @vitest-environment jsdom

import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

// The models list carries the cloud entries (the cloud picker options derive from it), and the details route answers
// per name. No llama.cpp model is installed, so only the cloud bypass of the installed-list gate can start the fetch.
// `vllmListed` stands in for the vLLM runtime listing or failing to list its model. `nodeDefault`, when set, is the
// list's node default and adds two installed llama.cpp models, the newer one first, neither marked as the default.
const { detailsByName, fetchedDetails, listing } = vi.hoisted(() => ({
	detailsByName: new Map<string, { maxContextTokens: number | null; effectiveContextTokens: number | null }>(),
	fetchedDetails: [] as string[],
	listing: { vllmListed: true, nodeDefault: undefined as string | undefined },
}));

const newerGguf = "rt:llamacpp/org/Small-GGUF:Q4_K_M";
const defaultGguf = "rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M";

function installedGguf(modelName: string, modifiedAtUtc: number) {
	return { modelName, provider: "engine", runtimeId: "llamacpp", kind: "Chat", modifiedAtUtc, isSelected: false };
}

vi.mock("@/core/api/generated/@tanstack/react-query.gen", () => ({
	listLocalModelsOptions: () => ({
		queryKey: ["listLocalModels"],
		queryFn: () =>
			Promise.resolve({
				selectedModelName: listing.nodeDefault,
				items: [
					...(listing.nodeDefault === undefined
						? []
						: [installedGguf(newerGguf, Date.UTC(2026, 10, 2)), installedGguf(defaultGguf, Date.UTC(2026, 10, 1))]),
					{ modelName: "gpt-5.6-sol", provider: "CodexOAuth", isReasoningCapable: true, isToolCapable: true },
					{
						modelName: "ext:local/model",
						provider: "external",
						kind: "Chat",
						isReasoningCapable: true,
						isReasoningEffortCapable: false,
						isThinkingSwitchCapable: false,
					},
					{ modelName: "my-azure-deployment", provider: "AzureFoundry", isReasoningCapable: false, isToolCapable: true },
					...(listing.vllmListed
						? [
								{
									modelName: "rt:vllm/qwen3-4b-instruct",
									provider: "engine",
									runtimeId: "vllm",
									artifactKey: "qwen3-4b-instruct",
									kind: "Chat",
									isReasoningCapable: false,
									isReasoningEffortCapable: false,
									isToolCapable: true,
								},
							]
						: []),
				],
			}),
	}),
	getLocalModelDetailsOptions: (options: { path: { modelName: string } }) => ({
		queryKey: ["getLocalModelDetails", options.path.modelName],
		queryFn: () => {
			fetchedDetails.push(options.path.modelName);
			const details = detailsByName.get(options.path.modelName);
			return details === undefined ? Promise.reject(new Error("404")) : Promise.resolve(details);
		},
	}),
}));

import { localDefaultModelValue } from "@/core/models/NodeChatModelSelection";
import { useChatModelSelection } from "@/features/chat/hooks/useChatModelSelection";
import { useNodeChatPreferencesStore } from "@/features/chat/stores/NodeChatPreferencesStore";
import { createProvidersWrapper } from "@/test/RenderWithProviders";

function renderSelection(selectedModel: string) {
	useNodeChatPreferencesStore.getState().actions.setSelectedModel(selectedModel);
	const { wrapper } = createProvidersWrapper();
	return renderHook(() => useChatModelSelection({ scopedModelPending: false }), { wrapper });
}

describe("useChatModelSelection context capacity for cloud selections", () => {
	afterEach(() => {
		detailsByName.clear();
		fetchedDetails.length = 0;
		useNodeChatPreferencesStore.getState().actions.setSelectedModel(localDefaultModelValue);
	});

	it("takes a Codex selection's declared window from its details", async () => {
		detailsByName.set("gpt-5.6-sol", { maxContextTokens: 272000, effectiveContextTokens: 272000 });

		const { result } = renderSelection("gpt-5.6-sol");

		await waitFor(() => expect(result.current.effectiveMaxContextTokens).toBe(272000));
	});

	it("leaves the capacity unknown for an Azure deployment whose window is not declared", async () => {
		detailsByName.set("my-azure-deployment", { maxContextTokens: null, effectiveContextTokens: null });

		const { result } = renderSelection("my-azure-deployment");

		// Waiting on the fetch itself keeps "unknown" from passing merely because details were never requested.
		await waitFor(() => expect(fetchedDetails).toContain("my-azure-deployment"));
		expect(result.current.selectedModel).toBe("my-azure-deployment");
		expect(result.current.effectiveMaxContextTokens).toBeUndefined();
	});
});

describe("useChatModelSelection reasoning effort", () => {
	afterEach(() => {
		useNodeChatPreferencesStore.getState().actions.setSelectedModel(localDefaultModelValue);
		useNodeChatPreferencesStore.getState().actions.setReasoningEffort("none");
	});

	it("keeps a graded preference while an external model without a switch loads", async () => {
		useNodeChatPreferencesStore.getState().actions.setReasoningEffort("high");

		const { result } = renderSelection("ext:local/model");

		await waitFor(() => expect(result.current.cloudModelOptions.some((item) => item.value === "ext:local/model")).toBe(true));
		expect(result.current.availableReasoningEfforts).toEqual([]);
		expect(result.current.reasoningEffort).toBe("none");
		expect(useNodeChatPreferencesStore.getState().reasoningEffort).toBe("high");
	});

	// A non-thinking vLLM model offers no reasoning control, so its turns must not go out as "on" either.
	it("sends none for a vLLM model that declares no reasoning and keeps the stored preference", async () => {
		useNodeChatPreferencesStore.getState().actions.setReasoningEffort("on");

		const { result } = renderSelection("rt:vllm/qwen3-4b-instruct");

		await waitFor(() => expect(result.current.availableReasoningEfforts).toEqual([]));
		expect(result.current.reasoningEffort).toBe("none");
		expect(useNodeChatPreferencesStore.getState().reasoningEffort).toBe("on");
	});
});

describe("useChatModelSelection details for the local default", () => {
	afterEach(() => {
		listing.nodeDefault = undefined;
		detailsByName.clear();
		fetchedDetails.length = 0;
	});

	// The node refuses a model-less send on a stale default instead of running an installed model, so the meter must not
	// show the newest installed model's details for it.
	it("shows no installed model's details for a stale node default", async () => {
		listing.nodeDefault = "unsloth/Qwen3.5-9B-GGUF:Q4_K_M";
		detailsByName.set(newerGguf, { maxContextTokens: 32768, effectiveContextTokens: 32768 });

		const { result } = renderSelection(localDefaultModelValue);

		await waitFor(() => expect(result.current.contextModelLabel).toBe("Qwen3.5-9B"));
		expect(result.current.effectiveMaxContextTokens).toBeUndefined();
		expect(fetchedDetails).not.toContain(newerGguf);
	});

	// A configured `rt:` default whose file is not installed keeps standing in for the newest installed model.
	it("keeps the installed stand-in for a node-run default that is not installed", async () => {
		listing.nodeDefault = "rt:llamacpp/org/Not-Installed-GGUF:Q4_K_M";
		detailsByName.set(newerGguf, { maxContextTokens: 32768, effectiveContextTokens: 32768 });

		const { result } = renderSelection(localDefaultModelValue);

		await waitFor(() => expect(result.current.effectiveMaxContextTokens).toBe(32768));
		expect(fetchedDetails).toContain(newerGguf);
	});
});

describe("useChatModelSelection with a pick its runtime failed to list", () => {
	afterEach(() => {
		listing.vllmListed = true;
		useNodeChatPreferencesStore.getState().actions.setSelectedModel(localDefaultModelValue);
	});

	// The removed reconcile effect wrote `local-default` here, erasing a valid pick because one runtime failed to list.
	it("keeps the stored pick, shows it as itself with the marker, and shows it normally once the list recovers", async () => {
		listing.vllmListed = false;
		useNodeChatPreferencesStore.getState().actions.setSelectedModel("rt:vllm/qwen3-4b-instruct");
		const { wrapper, queryClient } = createProvidersWrapper();
		const { result } = renderHook(() => useChatModelSelection({ scopedModelPending: false }), { wrapper });

		await waitFor(() =>
			expect(result.current.modelOptions.find((option) => option.value === "rt:vllm/qwen3-4b-instruct")?.statusLabel).toBe(
				"Unavailable in the current list",
			),
		);
		expect(result.current.selectedModel).toBe("rt:vllm/qwen3-4b-instruct");
		expect(useNodeChatPreferencesStore.getState().selectedModel).toBe("rt:vllm/qwen3-4b-instruct");
		expect(result.current.contextModelLabel).toBe("qwen3-4b-instruct");

		listing.vllmListed = true;
		await act(() => queryClient.invalidateQueries());

		await waitFor(() =>
			expect(result.current.modelOptions.find((option) => option.value === "rt:vllm/qwen3-4b-instruct")?.runtimeId).toBe("vllm"),
		);
		expect(result.current.modelOptions.filter((option) => option.value === "rt:vllm/qwen3-4b-instruct")).toHaveLength(1);
		expect(result.current.modelOptions.some((option) => option.statusLabel === "Unavailable in the current list")).toBe(false);
		expect(useNodeChatPreferencesStore.getState().selectedModel).toBe("rt:vllm/qwen3-4b-instruct");
	});
});
