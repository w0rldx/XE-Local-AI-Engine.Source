import type { TFunction } from "i18next";

import type { AgentOption } from "@/core/agents/models/AgentOption";
import { toNodeChatRequestModel } from "@/core/models/NodeChatModelSelection";
import { isNodeChatTurnParkedConflict, isNodeChatWorkflowRunLiveConflict } from "@/features/chat/api/NodeChatConflict";
import {
	clientWatchdogFailureCategory,
	StreamWatchdogError,
	streamWatchdogNotice,
} from "@/features/chat/api/NodeChatStreamGuard";
import { chatWriteErrorMessage } from "@/features/chat/models/ChatErrorMessage";
import type { ChatConversationModel } from "@/features/chat/models/ChatModels";

/**
 * The model a send names: the concrete pick exactly as selected, or undefined for the local-default sentinel. The loaded
 * option lists never decide it: a pick missing from a partial list (its runtime failed to list) would otherwise turn into
 * a model-less send, which a Codex session answers from the cloud. The node serves exactly the named model or refuses it,
 * a stale id with the shared re-select text.
 */
export function resolveRequestModel(model: string): string | undefined {
	return toNodeChatRequestModel(model);
}

/**
 * The agent a request resolves: agent mode is on, one is selected, AND it still exists in the live list (stale or
 * deleted ids fall back to the Default Assistant, which is no agent on the wire).
 */
export function effectiveAgent(
	agentModeEnabled: boolean,
	selectedAgentId: string,
	agentOptions: readonly AgentOption[],
): AgentOption | undefined {
	return agentModeEnabled && selectedAgentId ? agentOptions.find((agent) => agent.id === selectedAgentId) : undefined;
}

/** True for a placeholder-titled local conversation with no user message yet: its first send promotes the title. */
export function needsFirstSendTitle(conversation: ChatConversationModel): boolean {
	const hasPriorUserMessage = conversation.messages.some((message) => message.role === "user");
	const title = conversation.title.trim();
	return !hasPriorUserMessage && conversation.origin !== "remote" && (title.length === 0 || title === "New conversation");
}

/**
 * The failure a send or regenerate surfaces. A send against a remote-origin conversation is rejected by the server-side mutation
 * guard; over SignalR that arrives as a HubException leading with the ReadOnlyConversation token, not a 409. The client
 * watchdog is the ONE failure the browser itself raises, so it says so: its raw message ("Local chat stream timed out
 * (inter-chunk-stall).") reads like a node timeout and makes a premature client-side give-up indistinguishable from the
 * node's own ceiling. It gets a translated sentence plus its own reason code; every other error keeps the backend's
 * text, which names which node-side bound fired.
 */
export function sendFailureMessage(error: unknown, t: TFunction): { message: string; failureCategory: string | undefined } {
	const watchdogNotice = error instanceof StreamWatchdogError ? streamWatchdogNotice(error.category) : undefined;
	let message: string;
	if (isNodeChatWorkflowRunLiveConflict(error)) {
		message = t("pages.chat.workflowRunLive", "This conversation is running a workflow; answer through it or stop it first.");
	} else if (isNodeChatTurnParkedConflict(error)) {
		message = t(
			"pages.chat.turnParked",
			"A reply in this conversation is waiting for your answer. Answer the waiting card, then send again.",
		);
	} else if (watchdogNotice) {
		message = t(watchdogNotice.key, watchdogNotice.fallback);
	} else {
		message = chatWriteErrorMessage(error, t);
	}
	return { message, failureCategory: watchdogNotice ? clientWatchdogFailureCategory : undefined };
}
