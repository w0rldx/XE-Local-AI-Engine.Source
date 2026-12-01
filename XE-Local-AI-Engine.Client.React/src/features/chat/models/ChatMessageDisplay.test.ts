import i18next from "i18next";
import { afterEach, describe, expect, it } from "vitest";

import { deriveChatMessageDisplay } from "@/features/chat/models/ChatMessageDisplay";
import type { ChatMessageModel } from "@/features/chat/models/ChatModels";
import de from "@/locales/de.json";

function labelFor(role: ChatMessageModel["role"]): string {
	const message: ChatMessageModel = {
		id: "m1",
		conversationId: "c1",
		role,
		content: "hello",
		status: "completed",
		createdAt: "2026-09-24T10:00:00Z",
		sortOrder: 0,
	};
	return deriveChatMessageDisplay({
		message,
		isStreaming: false,
		showFeedbackControls: false,
		isWorkSessionConversation: false,
		t: i18next.t,
	}).label;
}

describe("deriveChatMessageDisplay role label", () => {
	afterEach(async () => {
		// The app's real i18next instance is shared by this file's tests.
		await i18next.changeLanguage("en");
	});

	it("labels the user and assistant turns from the bundle", async () => {
		expect(labelFor("user")).toBe("You");
		expect(labelFor("assistant")).toBe("Assistant");

		i18next.addResourceBundle("de", "translation", de, true, true);
		await i18next.changeLanguage("de");
		expect(labelFor("user")).toBe(de.pages.chat.roles.you);
		expect(labelFor("user")).toBe("Sie");
		expect(labelFor("assistant")).toBe("Assistent");
	});
});

describe("deriveChatMessageDisplay agent name", () => {
	afterEach(async () => {
		await i18next.changeLanguage("en");
	});

	function agentNameFor(agentName: string | undefined, isPlainConversation = false): string | undefined {
		return deriveChatMessageDisplay({
			message: {
				id: "m1",
				conversationId: "c1",
				role: "assistant",
				content: "hello",
				status: "completed",
				createdAt: "2026-09-24T10:00:00Z",
				sortOrder: 0,
				...(agentName === undefined ? {} : { agentName }),
			},
			isStreaming: false,
			showFeedbackControls: false,
			isWorkSessionConversation: false,
			isPlainConversation,
			t: i18next.t,
		}).agentDisplayName;
	}

	// The node stamps the seeded persona's English data-row name on every default turn; a German reader saw it as is.
	it("shows the seeded default persona in the reader's language and any other agent verbatim", async () => {
		i18next.addResourceBundle("de", "translation", de, true, true);
		await i18next.changeLanguage("de");

		expect(agentNameFor("Default Assistant")).toBe(de.pages.chat.defaultAgentName);
		expect(agentNameFor(undefined)).toBe(de.pages.chat.defaultAgentName);
		expect(agentNameFor("Mathematician")).toBe("Mathematician");
	});

	// A plain turn runs no agent, so the node stamps none; labelling it "Default Assistant" would claim a persona it never had.
	it("shows no agent on an unattributed turn of a plain conversation but keeps a stamped one", () => {
		expect(agentNameFor(undefined, true)).toBeUndefined();
		expect(agentNameFor("Mathematician", true)).toBe("Mathematician");
		expect(agentNameFor(undefined, false)).toBe("Default Assistant");
	});
});

describe("deriveChatMessageDisplay model label", () => {
	function modelLabelFor(model: string): string | undefined {
		return deriveChatMessageDisplay({
			message: {
				id: "m1",
				conversationId: "c1",
				role: "assistant",
				content: "hello",
				status: "completed",
				createdAt: "2026-09-24T10:00:00Z",
				sortOrder: 0,
				model,
			},
			isStreaming: false,
			showFeedbackControls: false,
			isWorkSessionConversation: false,
			t: i18next.t,
		}).modelLabel;
	}

	// The turn stores the routing id it ran on; the reader sees the model's name, not the runtime scheme that routed it.
	it("names a node-run model without its runtime scheme and any other model verbatim", () => {
		expect(modelLabelFor("rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M")).toBe("Model: unsloth/Qwen3.5-9B-GGUF:Q4_K_M");
		expect(modelLabelFor("rt:vllm/qwen3.5-9b-nvfp4")).toBe("Model: qwen3.5-9b-nvfp4");
		expect(modelLabelFor("gpt-5.6-sol")).toBe("Model: gpt-5.6-sol");
	});
});
