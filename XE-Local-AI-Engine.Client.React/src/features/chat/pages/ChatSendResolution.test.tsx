// @vitest-environment jsdom

import type { QueryClient } from "@tanstack/react-query";
import { act, cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import type { ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { ConfirmContext } from "@/core/ui/context/ConfirmContext";
import { nodeChatAdapter } from "@/features/chat/api/NodeChatAdapter";
import { nodeChatStreamEventTypes } from "@/features/chat/api/NodeChatStreamState";
import type { ChatConversationModel } from "@/features/chat/models/ChatModels";
import type { NodeChatStreamEventDto } from "@/features/chat/models/NodeChatStreamTypes";
import { Chat } from "@/features/chat/pages/Chat";
import { useNodeChatPreferencesStore } from "@/features/chat/stores/NodeChatPreferencesStore";
import { renderWithProviders } from "@/test/RenderWithProviders";

// The no-installed-model guidance renders a TanStack-router Link to /models whenever the fixture's model list
// is empty (the default below). Stub the router module so Chat mounts without a RouterProvider (mirrors
// ChatMessage.test.tsx's ModelNotInstalled Link stub).
vi.mock("@tanstack/react-router", async (importOriginal) => {
	const actual = await importOriginal<typeof import("@tanstack/react-router")>();
	return {
		...actual,
		Link: ({ children, to, ...props }: { children: ReactNode; to: string; [key: string]: unknown }) => (
			<a href={to} {...props}>
				{children}
			</a>
		),
	};
});

vi.mock("@/features/chat/api/NodeChatAdapter", () => ({
	nodeChatAdapter: {
		listConversations: vi.fn(),
		getConversation: vi.fn(),
		sendMessage: vi.fn(),
		regenerateMessage: vi.fn(),
		// Chat re-attaches on every conversation open; an idle conversation gets an empty stream back.
		resumeConversation: vi.fn(() => ({
			[Symbol.asyncIterator]: () => ({ next: async () => ({ done: true, value: undefined }) }),
		})),
		deleteConversation: vi.fn(),
		renameConversation: vi.fn(),
		setConversationPinned: vi.fn(),
		setConversationArchived: vi.fn(),
		setConversationMemoryExcluded: vi.fn(),
		branchConversation: vi.fn(),
		listMessageRevisions: vi.fn(),
		setMessageFeedback: vi.fn(),
		createConversation: vi.fn(),
		cancelMessage: vi.fn(),
		persistSelectedPath: vi.fn(),
	},
}));

const { listLocalModelsQueryFn } = vi.hoisted(() => ({
	listLocalModelsQueryFn: vi.fn(),
}));

vi.mock("@/core/api/generated/@tanstack/react-query.gen", async (importOriginal) => ({
	...(await importOriginal<typeof import("@/core/api/generated/@tanstack/react-query.gen")>()),
	...(await import("@/test/ChatWorkflowQueryStubs")).chatWorkflowQueryStubs,
	listLocalModelsOptions: vi.fn(() => ({
		queryKey: [{ _id: "listLocalModels" }],
		queryFn: () => listLocalModelsQueryFn(),
	})),
	getLocalModelDetailsOptions: vi.fn(() => ({
		queryKey: [{ _id: "getLocalModelDetails" }],
		queryFn: async () => ({}),
	})),
}));

vi.mock("@/features/chat/api/NodeChatConnection", () => ({
	nodeChatConnection: {
		status: "connected",
		subscribe: vi.fn(() => () => undefined),
		ensureConnection: vi.fn(() => Promise.resolve(undefined)),
	},
}));

vi.mock("@/core/agents/queries/useAgentDefinitions", () => ({
	useAgentDefinitions: () => ({
		data: [
			{ id: "private", name: "Private", kind: "Single", playbookEnabled: true, defaultTemporaryChat: true },
			{ id: "regular", name: "Regular", kind: "Single", playbookEnabled: true, defaultTemporaryChat: false },
		],
	}),
}));

const adapter = vi.mocked(nodeChatAdapter);

function makeConversation(id: string, title: string): ChatConversationModel {
	return {
		id,
		title,
		origin: "local",
		createdAt: "2026-05-24T00:00:00.000Z",
		updatedAt: "2026-05-24T00:00:00.000Z",
		messages: [],
	};
}

function deltaEvent(conversationId: string): NodeChatStreamEventDto {
	return {
		type: nodeChatStreamEventTypes.assistantStreaming,
		conversationId,
		messageId: "assistant-1",
		requestId: "request-1",
		status: "streaming",
		sequence: 1,
		occurredAtUtc: 1_700_000_000_000,
		delta: "partial",
		content: "partial",
	};
}

function completedEvent(conversationId: string): NodeChatStreamEventDto {
	return {
		type: nodeChatStreamEventTypes.assistantCompleted,
		conversationId,
		messageId: "assistant-1",
		requestId: "request-1",
		status: "completed",
		sequence: 2,
		occurredAtUtc: 1_700_000_000_001,
		content: "final answer",
	};
}

function renderChat(): { queryClient: QueryClient } {
	const confirmValue = { confirm: vi.fn().mockResolvedValue(true) };

	return renderWithProviders(
		<ConfirmContext.Provider value={confirmValue}>
			<Chat />
		</ConfirmContext.Provider>,
	);
}

describe("Chat send-conversation resolution", () => {
	beforeEach(() => {
		vi.clearAllMocks();
		adapter.listConversations.mockReset();
		adapter.setConversationMemoryExcluded.mockReset();
		listLocalModelsQueryFn.mockResolvedValue({
			items: [],
			selectedModelName: null,
			configuredDefaultModelName: null,
		});
	});

	afterEach(() => {
		cleanup();
		useNodeChatPreferencesStore.setState({ agentModeEnabled: false, selectedAgentId: "", selectedConversationId: "" });
	});

	function renderAgentChat(fields: Partial<ChatConversationModel> = {}, implicit = false) {
		useNodeChatPreferencesStore.setState({ agentModeEnabled: true, selectedAgentId: "private" });
		const conversation = { ...makeConversation("fresh", "Thread"), memoryExcluded: false, ...fields };
		adapter.listConversations.mockResolvedValue({ conversations: [conversation] });
		if (implicit) {
			adapter.listConversations.mockResolvedValueOnce({ conversations: [] });
		}
		adapter.createConversation.mockResolvedValue(conversation);
		adapter.getConversation.mockResolvedValue(conversation);
		adapter.setConversationMemoryExcluded.mockImplementation(async (id, value) => ({
			...conversation,
			id,
			memoryExcluded: value,
		}));
		adapter.sendMessage.mockImplementation(() => ({
			async *[Symbol.asyncIterator](): AsyncIterator<NodeChatStreamEventDto> {
				yield completedEvent(conversation.id);
			},
		}));
		renderChat();
		return conversation;
	}

	async function submitPrompt() {
		const input = await screen.findByTestId<HTMLTextAreaElement>("chat-input");
		fireEvent.change(input, { target: { value: "private question" } });
		fireEvent.keyDown(input, { key: "Enter" });
		return input;
	}

	it.each([false, true])("confirms exclusion before the first agent turn, implicit creation %s", async (implicit) => {
		const conversation = renderAgentChat({}, implicit);
		let release!: (value: ChatConversationModel) => void;
		adapter.setConversationMemoryExcluded.mockReturnValueOnce(
			new Promise((resolve) => {
				release = resolve;
			}),
		);

		const toggle = await screen.findByTestId<HTMLInputElement>("chat-temporary-toggle");
		await waitFor(() => expect(toggle.checked).toBe(true));
		const input = await submitPrompt();
		await waitFor(() => expect(adapter.setConversationMemoryExcluded).toHaveBeenCalledWith("fresh", true));
		fireEvent.keyDown(input, { key: "Enter" });
		expect(adapter.sendMessage).not.toHaveBeenCalled();
		expect(adapter.setConversationMemoryExcluded).toHaveBeenCalledTimes(1);
		expect(adapter.createConversation).toHaveBeenCalledTimes(implicit ? 1 : 0);
		if (implicit) {
			expect(adapter.createConversation).toHaveBeenCalledWith({ title: "private question" });
		}
		release({ ...conversation, memoryExcluded: true });
		await waitFor(() => expect(adapter.sendMessage).toHaveBeenCalledTimes(1));
		expect(adapter.sendMessage.mock.calls[0]?.[0]).toMatchObject({ conversationId: "fresh", agentDefinitionId: "private" });
	});

	it("keeps the unsent draft when saving temporary mode fails", async () => {
		renderAgentChat();
		adapter.setConversationMemoryExcluded.mockRejectedValueOnce(new Error("Cannot save privacy setting"));
		const toggle = await screen.findByTestId<HTMLInputElement>("chat-temporary-toggle");
		expect(toggle.checked).toBe(true);
		const input = await submitPrompt();
		await waitFor(() => expect(adapter.setConversationMemoryExcluded).toHaveBeenCalledWith("fresh", true));
		expect(await screen.findByText("Cannot save privacy setting")).toBeTruthy();
		expect(input.value).toBe("private question");
		expect(adapter.sendMessage).not.toHaveBeenCalled();

		fireEvent.keyDown(input, { key: "Enter" });
		await waitFor(() => expect(adapter.sendMessage).toHaveBeenCalledTimes(1));
		expect(adapter.setConversationMemoryExcluded).toHaveBeenCalledTimes(2);
	});

	it.each([
		{ id: "another", memoryExcluded: true },
		{ id: "fresh", memoryExcluded: false },
	])("refuses an unconfirmed privacy write for $id with exclusion $memoryExcluded", async (result) => {
		const conversation = renderAgentChat();
		adapter.setConversationMemoryExcluded.mockResolvedValueOnce({ ...conversation, ...result });
		await screen.findByTestId("chat-temporary-toggle");
		const input = await submitPrompt();
		expect(await screen.findByText("The server returned a response in an unexpected shape.")).toBeTruthy();
		expect(input.value).toBe("private question");
		expect(adapter.sendMessage).not.toHaveBeenCalled();
	});

	it.each([false, true])("honors the agent until an explicit choice, implicit creation %s", async (implicit) => {
		renderAgentChat({}, implicit);
		const toggle = await screen.findByTestId<HTMLInputElement>("chat-temporary-toggle");
		await waitFor(() => expect(toggle.checked).toBe(true));
		act(() => useNodeChatPreferencesStore.setState({ selectedAgentId: "regular" }));
		expect(toggle.checked).toBe(false);
		act(() => useNodeChatPreferencesStore.setState({ selectedAgentId: "private" }));
		expect(toggle.checked).toBe(true);
		expect(adapter.setConversationMemoryExcluded).not.toHaveBeenCalled();

		fireEvent.click(toggle);
		await waitFor(() => expect(adapter.setConversationMemoryExcluded).toHaveBeenCalledWith("fresh", false));
		await waitFor(() => {
			const saved = screen.getByTestId<HTMLInputElement>("chat-temporary-toggle");
			expect(saved.disabled).toBe(false);
			expect(saved.checked).toBe(false);
		});
		await submitPrompt();
		await waitFor(() => expect(adapter.sendMessage).toHaveBeenCalledTimes(1));
		expect(adapter.setConversationMemoryExcluded).toHaveBeenCalledTimes(1);
		expect(adapter.createConversation).toHaveBeenCalledTimes(implicit ? 1 : 0);
	});

	it.each<[string, Partial<ChatConversationModel>]>([
		["already temporary", { memoryExcluded: true }],
		["bound", { agentDefinitionId: "bound" }],
		["plain", { isPlain: true }],
		[
			"populated",
			{
				messages: [
					{
						id: "earlier",
						conversationId: "fresh",
						role: "user",
						content: "already here",
						status: "completed",
						createdAt: "2026-05-24T00:00:00.000Z",
						sortOrder: 1,
					},
				],
			},
		],
	])("preserves the conversation when it is %s", async (_, fields) => {
		renderAgentChat(fields);
		await waitFor(() => expect(adapter.resumeConversation).toHaveBeenCalled());
		await submitPrompt();
		await waitFor(() => expect(adapter.sendMessage).toHaveBeenCalledTimes(1));
		expect(adapter.setConversationMemoryExcluded).not.toHaveBeenCalled();
		expect(adapter.sendMessage.mock.calls[0]?.[0].agentDefinitionId).toBe(fields.isPlain ? undefined : "private");
	});

	it("sends to the newly-selected conversation, never the placeholder one, when Enter fires before its fetch resolves", async () => {
		const conversationA = makeConversation("conversation-a", "Thread A");
		const conversationB = makeConversation("conversation-b", "Thread B");
		adapter.listConversations.mockResolvedValue({ conversations: [conversationA, conversationB] });

		// Conversation B's full payload is deferred so that selecting B keeps A on screen via keepPreviousData
		// (isPlaceholderData), reproducing the fast-switch-then-Enter window.
		let resolveB: ((value: ChatConversationModel) => void) | undefined;
		adapter.getConversation.mockImplementation(async (id: string) => {
			if (id === "conversation-a") {
				return conversationA;
			}
			return new Promise<ChatConversationModel>((resolve) => {
				resolveB = resolve;
			});
		});

		adapter.sendMessage.mockImplementation(() => ({
			async *[Symbol.asyncIterator](): AsyncIterator<NodeChatStreamEventDto> {
				yield deltaEvent("conversation-b");
				yield completedEvent("conversation-b");
			},
		}));

		renderChat();
		// A loads first (default selection = first conversation).
		await screen.findByTestId("conversation-item-conversation-a");
		const input = await screen.findByTestId("chat-input");

		// Switch to B — its fetch is deferred, so A's payload stays mounted as placeholder data.
		fireEvent.click(screen.getByTestId("conversation-item-conversation-b"));

		// Fire Enter immediately, before B's payload settles.
		fireEvent.change(input, { target: { value: "hello B" } });
		fireEvent.keyDown(input, { key: "Enter" });

		// Let B's deferred fetch settle so the load-by-id path can resolve the correct conversation.
		await waitFor(() => expect(resolveB).toBeDefined());
		resolveB?.(conversationB);

		await waitFor(() => expect(adapter.sendMessage).toHaveBeenCalledTimes(1));
		// The send must target B — the previous conversation's id must never be used.
		for (const [request] of adapter.sendMessage.mock.calls) {
			expect((request as { conversationId: string }).conversationId).toBe("conversation-b");
		}
	});

	it("invalidates the local-model-details query after a completed turn so the context meter re-reads the effective window", async () => {
		const conversation = makeConversation("conversation-1", "Thread");
		adapter.listConversations.mockResolvedValue({ conversations: [conversation] });
		adapter.getConversation.mockResolvedValue(conversation);
		adapter.sendMessage.mockImplementation(() => ({
			async *[Symbol.asyncIterator](): AsyncIterator<NodeChatStreamEventDto> {
				yield deltaEvent("conversation-1");
				yield completedEvent("conversation-1");
			},
		}));

		const { queryClient } = renderChat();
		const invalidateSpy = vi.spyOn(queryClient, "invalidateQueries");

		await screen.findByTestId("conversation-item-conversation-1");
		const input = await screen.findByTestId("chat-input");

		fireEvent.change(input, { target: { value: "hello" } });
		fireEvent.click(screen.getByTestId("chat-send-button"));

		await waitFor(() => expect(adapter.sendMessage).toHaveBeenCalledTimes(1));

		// The terminal refresh must invalidate the model-details query (partial-object match on the single-element
		// hey-api key), so a pre-warm capacity of 262k gives way to the real launched window once the model is warm.
		await waitFor(() => {
			const invalidatedDetails = invalidateSpy.mock.calls.some((call) => {
				const key = (call[0] as { queryKey?: readonly unknown[] } | undefined)?.queryKey;
				const first = key?.[0] as { _id?: string } | undefined;
				return first?._id === "getLocalModelDetails";
			});
			expect(invalidatedDetails).toBe(true);
		});
	});
});
