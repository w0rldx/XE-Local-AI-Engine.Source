// @vitest-environment jsdom

import { cleanup, fireEvent, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { ModelOption } from "@/core/models/ModelOption";
import { localDefaultModelValue } from "@/core/models/NodeChatModelSelection";
import { ModelSelectorCard } from "@/features/chat/components/ModelSelectorCard";
// The shared provider stack — used here rather than the sibling suite's hand-rolled Mantine wrapper because these
// section titles and egress cues are INTERPOLATED translations, which need the app's real i18next instance to resolve.
import { renderWithProviders } from "@/test/RenderWithProviders";

function localDefaultOption(): ModelOption {
	return { value: localDefaultModelValue, label: "Local default", displayName: "Local runtime default" };
}

function chatOption(value: string): ModelOption {
	return { value, label: value };
}

function externalOption(value: string, connectionId: string, connectionName: string, declaredLocality: string): ModelOption {
	return {
		value,
		label: value,
		displayName: value,
		provider: "external",
		externalConnectionId: connectionId,
		externalConnectionName: connectionName,
		declaredLocality,
	};
}

function runtimeOption(runtimeId: string, artifactKey: string): ModelOption {
	const value = `rt:${runtimeId}/${artifactKey}`;
	return { value, label: value, provider: "engine", runtimeId, artifactKey };
}

function codexOption(value: string): ModelOption {
	return { value, label: value, displayName: value, isCloud: true, provider: "CodexOAuth" };
}

describe("ModelSelectorCard — external-provider sections", () => {
	afterEach(() => {
		cleanup();
	});

	it("renders one section per external connection instead of folding them into the Codex group", async () => {
		renderWithProviders(
			<ModelSelectorCard
				modelOptions={[localDefaultOption(), chatOption("llama3:8b")]}
				cloudModelOptions={[
					codexOption("gpt-5.3-codex-spark"),
					externalOption("ext:unsloth-box/qwen3-27b", "unsloth-box", "Unsloth box", "local"),
					externalOption("ext:gateway/gpt-4o", "gateway", "Gateway", "cloud"),
				]}
				selectedModel={localDefaultModelValue}
				onModelChange={vi.fn()}
			/>,
		);

		fireEvent.click(screen.getByTestId("chat-model-selector-trigger"));

		expect(await screen.findByText("External · Unsloth box (1)")).toBeTruthy();
		expect(screen.getByText("External · Gateway (1)")).toBeTruthy();
		// The Codex group counts only the Codex entry — external options are no longer swept into it.
		expect(screen.getByText("Cloud (Codex) (1)")).toBeTruthy();
	});

	it("says a declared-local endpoint stays on the network, and names where a declared-cloud one sends", async () => {
		renderWithProviders(
			<ModelSelectorCard
				modelOptions={[localDefaultOption()]}
				cloudModelOptions={[
					externalOption("ext:unsloth-box/qwen3-27b", "unsloth-box", "Unsloth box", "local"),
					externalOption("ext:gateway/gpt-4o", "gateway", "Gateway", "cloud"),
				]}
				selectedModel={localDefaultModelValue}
				onModelChange={vi.fn()}
			/>,
		);

		fireEvent.click(screen.getByTestId("chat-model-selector-trigger"));

		const localCue = await screen.findByTestId("chat-model-selector-cloud-egress-ext:unsloth-box/qwen3-27b");
		expect(localCue.textContent).toBe("Local network");
		expect(screen.getByTestId("chat-model-selector-cloud-egress-ext:gateway/gpt-4o").textContent).toBe("Sent to Gateway");
	});

	// The node's own runtimes are listed by the engine, one section each: llama.cpp beside the local default, vLLM
	// under its own heading, never among the external connections.
	it("groups the node's own models by runtime", async () => {
		renderWithProviders(
			<ModelSelectorCard
				modelOptions={[
					localDefaultOption(),
					runtimeOption("llamacpp", "org/Model-GGUF:Q4_K_M"),
					runtimeOption("vllm", "qwen3-4b"),
					runtimeOption("vllm", "qwen3-8b"),
				]}
				selectedModel={localDefaultModelValue}
				onModelChange={vi.fn()}
			/>,
		);

		fireEvent.click(screen.getByTestId("chat-model-selector-trigger"));

		expect(await screen.findByText("Available models (2)")).toBeTruthy();
		expect(screen.getByText("vLLM (this node) (2)")).toBeTruthy();
		expect(screen.getByTestId("chat-model-selector-option-rt:vllm/qwen3-4b")).toBeTruthy();
		expect(screen.queryByText(/^External/)).toBeNull();
	});

	it("selects an external model straight from its section", async () => {
		const onModelChange = vi.fn();
		renderWithProviders(
			<ModelSelectorCard
				modelOptions={[localDefaultOption()]}
				cloudModelOptions={[externalOption("ext:unsloth-box/qwen3-27b", "unsloth-box", "Unsloth box", "local")]}
				selectedModel={localDefaultModelValue}
				onModelChange={onModelChange}
			/>,
		);

		fireEvent.click(screen.getByTestId("chat-model-selector-trigger"));
		fireEvent.click(await screen.findByTestId("chat-model-selector-option-ext:unsloth-box/qwen3-27b"));

		expect(onModelChange).toHaveBeenCalledWith("ext:unsloth-box/qwen3-27b");
	});

	// Search visibility and the empty-state notice used to be computed from the LOCAL list alone, which left an
	// external-only node without a search box while telling the operator it has no chat-capable models — with a dozen
	// listed right underneath.
	it("shows the search box once the whole dropdown is long enough, whatever section the options sit in", async () => {
		renderWithProviders(
			<ModelSelectorCard
				modelOptions={[localDefaultOption()]}
				cloudModelOptions={Array.from({ length: 6 }, (_unused, index) =>
					externalOption(`ext:unsloth-box/model-${index}`, "unsloth-box", "Unsloth box", "local"),
				)}
				selectedModel={localDefaultModelValue}
				onModelChange={vi.fn()}
			/>,
		);

		fireEvent.click(screen.getByTestId("chat-model-selector-trigger"));

		expect(await screen.findByTestId("chat-model-selector-search")).toBeTruthy();
	});

	it("does not claim there are no chat-capable models while external ones are listed", async () => {
		renderWithProviders(
			<ModelSelectorCard
				modelOptions={[localDefaultOption()]}
				cloudModelOptions={[externalOption("ext:unsloth-box/qwen3-27b", "unsloth-box", "Unsloth box", "local")]}
				selectedModel={localDefaultModelValue}
				onModelChange={vi.fn()}
			/>,
		);

		fireEvent.click(screen.getByTestId("chat-model-selector-trigger"));

		expect(await screen.findByTestId("chat-model-selector-option-ext:unsloth-box/qwen3-27b")).toBeTruthy();
		expect(screen.queryByTestId("chat-model-selector-no-chat-models")).toBeNull();
	});

	it("still says so when the node has no chat model of any kind", async () => {
		renderWithProviders(
			<ModelSelectorCard modelOptions={[localDefaultOption()]} selectedModel={localDefaultModelValue} onModelChange={vi.fn()} />,
		);

		fireEvent.click(screen.getByTestId("chat-model-selector-trigger"));

		expect(await screen.findByTestId("chat-model-selector-no-chat-models")).toBeTruthy();
	});
});
