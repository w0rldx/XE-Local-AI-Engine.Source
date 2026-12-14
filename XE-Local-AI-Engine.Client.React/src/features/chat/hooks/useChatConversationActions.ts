import { useMutation, useQueryClient } from "@tanstack/react-query";
import { useCallback, useState } from "react";
import { useTranslation } from "react-i18next";

import { nodeChatQueryKeys } from "@/core/chat/queries/NodeChatQueryKeys";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { nodeChatAdapter } from "@/features/chat/api/NodeChatAdapter";
import { isNodeChatReadOnlyConflict } from "@/features/chat/api/NodeChatConflict";
import { chatErrorMessage, chatWriteErrorMessage } from "@/features/chat/models/ChatErrorMessage";
import type { ChatConversationModel } from "@/features/chat/models/ChatModels";
import { type ChatSamplingOptions, toWireSamplingOptions } from "@/features/chat/models/ChatSamplingOptions";
import { forgetWebContentAutoAccept } from "@/features/chat/stores/WebContentAutoAcceptStore";
import { useChatWorkflowStore } from "@/features/chat/workflow/ChatWorkflowStore";

/** Only a new, unbound chat can inherit the first selected agent's default. */
function canDefaultToTemporary(conversation: ChatConversationModel): boolean {
	return (
		conversation.origin === "local" &&
		!conversation.isPlain &&
		!conversation.agentDefinitionId &&
		!conversation.memoryExcluded &&
		conversation.messages.length === 0
	);
}

interface ChatConversationActionsInput {
	selected?: ChatConversationModel;
	defaultTemporaryChat?: boolean;
	resolveSendConversation: (content: string) => Promise<ChatConversationModel>;
	cacheConversation: (conversation: ChatConversationModel) => void;
	refreshConversation: (conversationId: string) => Promise<void>;
	setStreamError: (message: string | undefined) => void;
	requestedConversationId: string;
	setRequestedConversationId: (conversationId: string) => void;
	markConversationTitled: (conversationId: string) => void;
	forgetConversationTitle: (conversationId: string) => void;
	markConversationDeleted: (conversationId: string) => void;
	unmarkConversationDeleted: (conversationId: string) => void;
}

/** The conversation list's writes: rename, pin, archive, temporary, plain, sampling settings and delete. */
export function useChatConversationActions({
	selected,
	defaultTemporaryChat,
	resolveSendConversation,
	cacheConversation,
	refreshConversation,
	setStreamError,
	requestedConversationId,
	setRequestedConversationId,
	markConversationTitled,
	forgetConversationTitle,
	markConversationDeleted,
	unmarkConversationDeleted,
}: ChatConversationActionsInput) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const queryClient = useQueryClient();
	const [mutatingConversationId, setMutatingConversationId] = useState<string | undefined>();

	const runConversationMutation = useCallback(
		async (conversationId: string, mutate: () => Promise<ChatConversationModel>): Promise<void> => {
			setStreamError(undefined);
			setMutatingConversationId(conversationId);
			try {
				const updated = await mutate();
				cacheConversation(updated);
				await refreshConversation(updated.id);
			} catch (error) {
				setStreamError(chatWriteErrorMessage(error, t));
				// Remote-origin conversations are view-only; the node rejects writes with a 409. Refresh so the UI
				// re-reflects authoritative (unchanged) server state.
				if (isNodeChatReadOnlyConflict(error)) {
					await refreshConversation(conversationId);
				}
			} finally {
				setMutatingConversationId(undefined);
			}
		},
		[cacheConversation, refreshConversation, setStreamError, t],
	);

	const handleRenameConversation = useCallback(
		(conversationId: string, title: string): void => {
			markConversationTitled(conversationId);
			runConversationMutation(conversationId, () => nodeChatAdapter.renameConversation(conversationId, title)).catch(
				(error: unknown) => setStreamError(chatErrorMessage(error)),
			);
		},
		[markConversationTitled, runConversationMutation, setStreamError],
	);

	const handleToggleConversationPinned = useCallback(
		(conversationId: string, isPinned: boolean): void => {
			runConversationMutation(conversationId, () => nodeChatAdapter.setConversationPinned(conversationId, isPinned)).catch(
				(error: unknown) => setStreamError(chatErrorMessage(error)),
			);
		},
		[runConversationMutation, setStreamError],
	);

	const handleToggleConversationArchived = useCallback(
		(conversationId: string, archived: boolean): void => {
			runConversationMutation(conversationId, () => nodeChatAdapter.setConversationArchived(conversationId, archived)).catch(
				(error: unknown) => setStreamError(chatErrorMessage(error)),
			);
		},
		[runConversationMutation, setStreamError],
	);

	// An unbound draft's stored false cannot distinguish an explicit choice from the initial value.
	const [learningAllowed, setLearningAllowed] = useState<ReadonlySet<string>>(() => new Set());
	const temporaryDefault =
		defaultTemporaryChat === true && (!selected || (canDefaultToTemporary(selected) && !learningAllowed.has(selected.id)));
	const [savingTemporary, setSavingTemporary] = useState(false);
	const saveTemporary = useCallback(
		async (id: string, value: boolean) => {
			const saved = await nodeChatAdapter.setConversationMemoryExcluded(id, value);
			if (saved.id !== id || saved.memoryExcluded !== value) {
				throw new Error(t("errorMessages.unexpectedResponseShape"));
			}
			return saved;
		},
		[t],
	);

	const handleToggleConversationMemoryExcluded = useCallback(
		(conversationId: string, memoryExcluded: boolean): void => {
			setSavingTemporary(true);
			runConversationMutation(conversationId, async () => {
				const id = conversationId || (await resolveSendConversation("")).id;
				const saved = await saveTemporary(id, memoryExcluded);
				if (!memoryExcluded && canDefaultToTemporary(saved)) {
					setLearningAllowed((previous) => new Set(previous).add(id));
				}
				return saved;
			})
				.catch((error: unknown) => setStreamError(chatErrorMessage(error)))
				.finally(() => setSavingTemporary(false));
		},
		[resolveSendConversation, runConversationMutation, saveTemporary, setStreamError],
	);

	const prepareTemporary = async (content: string): Promise<ChatConversationModel> => {
		setSavingTemporary(true);
		try {
			const target = await resolveSendConversation(content);
			if (!canDefaultToTemporary(target) || learningAllowed.has(target.id)) {
				return target;
			}
			const saved = await saveTemporary(target.id, true);
			cacheConversation(saved);
			return saved;
		} catch (error) {
			setStreamError(chatWriteErrorMessage(error, t));
			throw error;
		} finally {
			setSavingTemporary(false);
		}
	};

	// Set a conversation's plain mode and custom system prompt; later turns only. Same mutation path as pin/archive.
	const handleSetConversationPlain = useCallback(
		(conversationId: string, isPlain: boolean, plainSystemPrompt: string | undefined): void => {
			runConversationMutation(conversationId, () =>
				nodeChatAdapter.setConversationPlain(conversationId, isPlain, plainSystemPrompt),
			)
				// The estimate's key does not carry the mode or the prompt, so a cached one is now wrong.
				.then(() => queryClient.invalidateQueries({ queryKey: nodeChatQueryKeys.contextEstimates(conversationId) }))
				.catch((error: unknown) => setStreamError(chatErrorMessage(error)));
		},
		[queryClient, runConversationMutation, setStreamError],
	);

	// Store (or, with undefined, clear) the conversation's own sampling settings. An empty object is kept as "model
	// defaults", which differs from clearing: a cleared conversation follows this browser's defaults again.
	// It rejects on a refused write, so the sampling dialog can show the error and keep the draft.
	const handleSetConversationSamplingOptions = useCallback(
		async (conversationId: string, samplingOptions: ChatSamplingOptions | undefined): Promise<void> => {
			const updated = await nodeChatAdapter.setConversationSamplingOptions(
				conversationId,
				samplingOptions === undefined ? undefined : (toWireSamplingOptions(samplingOptions) ?? {}),
			);
			cacheConversation(updated);
			await Promise.all([
				refreshConversation(conversationId),
				// The estimate's key carries the output reserve and window the old settings sent.
				queryClient.invalidateQueries({ queryKey: nodeChatQueryKeys.contextEstimates(conversationId) }),
			]);
		},
		[cacheConversation, queryClient, refreshConversation],
	);

	const deleteConversationMutation = useMutation({
		mutationFn: (conversationId: string) => nodeChatAdapter.deleteConversation(conversationId),
		onSuccess: async (_result, conversationId) => {
			// Drop the deleted thread from caches and, when it was the open one, clear the selection so the
			// list falls back to the newest remaining conversation.
			queryClient.removeQueries({ queryKey: nodeChatQueryKeys.conversation(conversationId) });
			if (requestedConversationId === conversationId) {
				setRequestedConversationId("");
			}
			forgetConversationTitle(conversationId);
			forgetWebContentAutoAccept(conversationId);
			useChatWorkflowStore.getState().actions.forgetConversation(conversationId);
			await queryClient.invalidateQueries({ queryKey: nodeChatQueryKeys.conversations() });
		},
	});

	const deleteConversation = useCallback(
		async (conversationId: string, skipConfirm: boolean): Promise<void> => {
			// Shift-click skips the confirm and deletes immediately, mirroring the platform client.
			if (!skipConfirm) {
				const confirmed = await confirm({
					title: t("pages.chat.conversationList.delete", "Delete"),
					description: t("pages.chat.conversationList.deleteConfirm", "Delete this conversation? This cannot be undone."),
					confirmationText: t("pages.chat.conversationList.delete", "Delete"),
					cancellationText: t("common.cancel", "Cancel"),
				});
				if (!confirmed) {
					return;
				}
			}

			markConversationDeleted(conversationId);

			setStreamError(undefined);
			setMutatingConversationId(conversationId);
			try {
				await deleteConversationMutation.mutateAsync(conversationId);
			} catch (error) {
				// The delete failed, so the conversation still exists and stays visible/selectable. Roll back the
				// pre-emptive "deleted" marker set above — otherwise the streaming loop's has(id) guard
				// treats the surviving thread as removed and silently refuses to stream to it: a permanently
				// un-chattable zombie until reload.
				unmarkConversationDeleted(conversationId);
				setStreamError(chatWriteErrorMessage(error, t));
				if (isNodeChatReadOnlyConflict(error)) {
					await refreshConversation(conversationId);
				}
			} finally {
				setMutatingConversationId(undefined);
			}
		},
		[
			confirm,
			deleteConversationMutation,
			markConversationDeleted,
			refreshConversation,
			setStreamError,
			t,
			unmarkConversationDeleted,
		],
	);

	const handleDeleteConversation = useCallback(
		(conversationId: string, skipConfirm: boolean): void => {
			deleteConversation(conversationId, skipConfirm).catch((error: unknown) => setStreamError(chatErrorMessage(error)));
		},
		[deleteConversation, setStreamError],
	);

	return {
		temporaryDefault,
		savingTemporary,
		prepareTemporary,
		mutatingConversationId,
		handleRenameConversation,
		handleToggleConversationPinned,
		handleToggleConversationArchived,
		handleToggleConversationMemoryExcluded,
		handleSetConversationPlain,
		handleSetConversationSamplingOptions,
		handleDeleteConversation,
	};
}
