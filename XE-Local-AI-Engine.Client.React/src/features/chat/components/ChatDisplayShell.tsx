import { ActionIcon, Alert, Box, Drawer, Group, Paper, Stack, Switch, Text, Tooltip, VisuallyHidden } from "@mantine/core";
import { useDisclosure } from "@mantine/hooks";
import { IconInfoCircle, IconLayoutSidebar, IconUpload } from "@tabler/icons-react";
import { useQuery } from "@tanstack/react-query";
import { useCallback, useLayoutEffect, useMemo, useRef } from "react";
import { useTranslation } from "react-i18next";

import { getNodeSettingsOptions } from "@/core/api/generated/@tanstack/react-query.gen";
import { defaultChatUiCapabilities } from "@/core/chat/models/ChatCapabilityGates";
import { conversationDisplayTitle } from "@/core/chat/models/ConversationDisplayTitle";
import { isCompactViewport, TWO_PANE_BREAKPOINT } from "@/core/layout/constants/LayoutBreakpoints";
import useWindowDimensions from "@/core/layout/hooks/useWindowDimensions";
import { ChatInputArea } from "@/features/chat/components/ChatInputArea";
import { ChatMessageList } from "@/features/chat/components/ChatMessageList";
import { ConversationList } from "@/features/chat/components/ConversationList";
import { PlainConversationControls } from "@/features/chat/components/PlainConversationControls";
import { usePaneFileDrop } from "@/features/chat/hooks/usePaneFileDrop";
import { answerNowMessageId } from "@/features/chat/models/ChatAnswerNow";
import type { ChatDisplayShellProps } from "@/features/chat/models/ChatModels";

const EMPTY_TIMELINE_ENTRIES: ChatDisplayShellProps["timelineEntries"] = [];
// Stable empty default for the optional agentOptions prop — a fresh `[]` default would allocate a new array
// reference every render (same reasoning as EMPTY_TIMELINE_ENTRIES above).
const EMPTY_AGENT_OPTIONS: ChatDisplayShellProps["agentOptions"] = [];
const EMPTY_COMMAND_OPTIONS: ChatDisplayShellProps["commandOptions"] = [];

// The single-column pane's floor on a compact viewport: the header, the one-row composer and a few lines of messages.
// Without it a phone in landscape squeezed the message list to zero and the composer ran past the card; with it the
// page scrolls instead.
const COMPACT_CHAT_PANE_MIN_HEIGHT = 280;

/* eslint-disable react-doctor/no-inline-exhaustive-style -- A few responsive Mantine styles depend on live pane state; extracting them would not make them static. */

export function ChatDisplayShell({
	conversations,
	selectedConversationId,
	modelOptions,
	cloudModelOptions,
	selectedModel,
	reasoningEffort,
	availableReasoningEfforts,
	activeModelToolCapable = false,
	activeModelMultimodal = false,
	toolsEnabled = false,
	knowledgeBaseEnabled = false,
	knowledgeBaseHasDocuments = true,
	knowledgeCollection,
	contextUsage,
	maxMessageSizeKb,
	streamingMessage,
	timelineEntries = EMPTY_TIMELINE_ENTRIES,
	capabilities = defaultChatUiCapabilities,
	inputStatus,
	conversationSearchQuery,
	conversationSearchResults,
	showArchivedConversations,
	conversationListTruncated = false,
	onShowAllConversations,
	mutatingConversationId,
	onSelectConversation,
	onCreateConversation,
	onToggleConversationList,
	onModelChange,
	onReasoningEffortChange,
	onToggleTools,
	onToggleKnowledgeBase,
	agentControlsAvailable = false,
	agentModeEnabled = false,
	conversationAgentBound = false,
	selectedAgentId = "",
	agentOptions = EMPTY_AGENT_OPTIONS,
	commandOptions = EMPTY_COMMAND_OPTIONS,
	onSelectAgent,
	attachments,
	pendingUploads,
	onUploadFiles,
	onRemoveAttachment,
	onSend,
	onCancel,
	onRegenerate,
	onConversationSearchChange,
	onToggleShowArchivedConversations,
	onRenameConversation,
	onToggleConversationPinned,
	onToggleConversationArchived,
	boundAgentMemoryEnabled = false,
	temporaryDefault = false,
	savingTemporary = false,
	onToggleConversationMemoryExcluded,
	onSetConversationPlain,
	onSetConversationSamplingOptions,
	selectedConversationLoaded = false,
	onDeleteConversation,
	onExportConversation,
	onExportAllConversations,
	onImportConversations,
	importingConversations = false,
	onBranchFromMessage,
	activeRevisionByGroup,
	onSelectRevision,
	feedbackByMessageId,
	pendingFeedbackMessageId,
	onSubmitFeedback,
	conversationListCollapsed = false,
	hideConversationList = false,
	isWorkSessionConversation = false,
	disabledNotice,
	isLoadingMessages = false,
	messagesLoadFailed = false,
	messagesLoadErrorText,
	onRetryLoadMessages,
	workflow,
}: ChatDisplayShellProps) {
	const { t } = useTranslation();
	// The UI mode and the thinking-budget ladder off the node-settings query the layout guard already primed, read from
	// cache only so the chat adds no request. Anything but "simple" is Advanced, the same failure direction as useUiMode.
	const { data: nodeSettings } = useQuery({ ...getNodeSettingsOptions(), enabled: false });
	const showTurnThroughput = nodeSettings?.uiMode !== "simple";
	const conversation = conversations.find((item) => item.id === selectedConversationId);
	// A plain conversation runs no agent, tools or knowledge base, so the composer hides those pickers; the server
	// enforces the same rule and rejects an agent pick on a plain conversation.
	const isPlainConversation = conversation?.isPlain === true;
	const composerCapabilities = useMemo(
		() =>
			isPlainConversation ? { ...capabilities, showLocalToolControls: false, showKnowledgeBaseControls: false } : capabilities,
		[capabilities, isPlainConversation],
	);
	// A workflow runs agent nodes, which plain mode opts out of, so its picker goes too. Without that picker the toolbar
	// has no labelled picker to prefer over the context readout, so the readout and its buttons keep their place.
	const composerWorkflow = useMemo(
		() => (isPlainConversation && workflow ? { ...workflow, selector: undefined } : workflow),
		[workflow, isPlainConversation],
	);
	const answerNowTarget = answerNowMessageId(
		streamingMessage,
		modelOptions.find((option) => option.value === selectedModel),
		reasoningEffort,
	);
	// Below TWO_PANE_BREAKPOINT the conversation list moves into a drawer. On a compact viewport (phone, or phone
	// landscape) the pane also drops to the smallest padding and gaps, because every pixel of height the chrome keeps is
	// taken from the message list.
	const { width, height } = useWindowDimensions();
	const isMobile = width < TWO_PANE_BREAKPOINT;
	const isCompact = isCompactViewport(width, height);
	const [conversationDrawerOpened, { open: openConversationDrawer, close: closeConversationDrawer }] = useDisclosure(false);

	// The sidebar renders only conversation summaries (title, preview, timestamp, pin/archive/origin), never the
	// message body. During generation the parent re-folds the live conversation into `conversations` every token, so
	// passing it straight through would defeat ConversationList's memo and re-render every row per token. Project a
	// signature over just the fields the sidebar shows and return a reference-stable array while that signature is
	// unchanged. The commit-phase update preserves concurrent-render safety; the current render uses the incoming array
	// immediately when the signature changes, so the sidebar never displays a stale summary.
	const sidebarSignature = conversations
		.map(
			(item) =>
				`${item.id}\u0000${item.title}\u0000${item.lastMessagePreview ?? ""}\u0000${item.lastActivity ?? ""}\u0000${item.updatedAt ?? ""}\u0000${item.isPinned ? 1 : 0}${item.isArchived ? 1 : 0}\u0000${item.origin ?? ""}`,
		)
		.join("");
	const stableSidebarRef = useRef({ signature: sidebarSignature, value: conversations });
	const sidebarConversations =
		stableSidebarRef.current.signature === sidebarSignature ? stableSidebarRef.current.value : conversations;
	useLayoutEffect(() => {
		if (stableSidebarRef.current.signature !== sidebarSignature) {
			stableSidebarRef.current = { signature: sidebarSignature, value: conversations };
		}
	}, [conversations, sidebarSignature]);

	const handleSelectConversation = useCallback(
		(conversationId: string) => {
			onSelectConversation(conversationId);
			if (isMobile) {
				closeConversationDrawer();
			}
		},
		[onSelectConversation, isMobile, closeConversationDrawer],
	);

	// Pane-level file drop: a user can drop files anywhere on the chat window (message list + composer), not only on the
	// composer's paperclip. Gated by the same capability + wired handler as the composer, and suppressed while the input
	// is disabled / mid-send. Drops onto the composer itself are handled there (it stops propagation), so this never
	// double-fires for the same drop. A drop the composer refuses (a workflow that disables it or takes no attachments)
	// bubbles here unstopped, so the pane refuses on the same workflow conditions.
	const fileDropEnabled =
		capabilities.showFileAttachmentControls &&
		Boolean(onUploadFiles) &&
		!inputStatus.chatInputDisabled &&
		!inputStatus.isSending &&
		workflow?.composerDisabled !== true &&
		workflow?.attachmentsDisabledHint === undefined;
	const { isFileDragActive, dropProps } = usePaneFileDrop(fileDropEnabled, (files) => onUploadFiles?.(files));

	const conversationList = (
		<ConversationList
			conversations={sidebarConversations}
			selectedConversationId={selectedConversationId}
			collapsed={isMobile ? false : conversationListCollapsed}
			embedded={isMobile}
			disabled={inputStatus.chatInputDisabled}
			searchQuery={conversationSearchQuery}
			searchResults={conversationSearchResults}
			showArchived={showArchivedConversations}
			truncated={conversationListTruncated}
			onShowAll={onShowAllConversations}
			mutatingConversationId={mutatingConversationId}
			onCreateConversation={onCreateConversation}
			onSelect={handleSelectConversation}
			onToggleCollapse={onToggleConversationList}
			onSearchChange={onConversationSearchChange}
			onToggleShowArchived={onToggleShowArchivedConversations}
			onRename={onRenameConversation}
			onTogglePin={onToggleConversationPinned}
			onToggleArchive={onToggleConversationArchived}
			onDelete={onDeleteConversation}
			onExport={onExportConversation}
			onExportAll={onExportAllConversations}
			onImportFile={onImportConversations}
			importing={importingConversations}
		/>
	);

	const windowTitle = conversationDisplayTitle(conversation?.title, t) || t("pages.chat.windowTitle", "Chat window");
	const chatPaneHeader = (
		<Stack gap={4}>
			<Group gap="xs" wrap="nowrap" align="center">
				{isMobile && !hideConversationList ? (
					<Tooltip label={t("pages.chat.conversationList.show", "Expand sidebar")}>
						<ActionIcon
							variant="subtle"
							onClick={openConversationDrawer}
							aria-label={t("pages.chat.conversationList.show", "Expand sidebar")}
							data-testid="chat-conversations-toggle"
						>
							<IconLayoutSidebar size={18} />
						</ActionIcon>
					</Tooltip>
				) : null}
				{/* An owner page (a work session) already shows this title as its own heading right above the pane, so
				    there it stays only for assistive technology instead of appearing twice. */}
				{hideConversationList ? (
					<VisuallyHidden data-testid="chat-window-title">{windowTitle}</VisuallyHidden>
				) : (
					<Text fw={700} data-testid="chat-window-title" style={{ flex: 1, minWidth: 0 }} lineClamp={1} title={windowTitle}>
						{windowTitle}
					</Text>
				)}
				{/* Temporary-chat toggle: shown only when the bound agent has adaptive memory enabled. A temporary chat
				    still USES existing memory; it just won't teach the agent new memory from this thread. */}
				{boundAgentMemoryEnabled && onToggleConversationMemoryExcluded && (conversation || !selectedConversationId) ? (
					<Tooltip
						label={t(
							"pages.chat.temporaryChat.tooltip",
							"This chat won't teach the agent new memory; it still uses existing memory.",
						)}
						withArrow={true}
						multiline={true}
						maw={240}
					>
						<Switch
							size="xs"
							labelPosition="left"
							label={t("pages.chat.temporaryChat.label", "Temporary chat")}
							checked={conversation?.memoryExcluded || temporaryDefault}
							disabled={savingTemporary}
							onChange={(event) => onToggleConversationMemoryExcluded(selectedConversationId, event.currentTarget.checked)}
							data-testid="chat-temporary-toggle"
						/>
					</Tooltip>
				) : null}
				{onSetConversationPlain && conversation ? (
					<PlainConversationControls
						conversation={conversation}
						disabled={inputStatus.isSending}
						onSetConversationPlain={onSetConversationPlain}
					/>
				) : null}
			</Group>
		</Stack>
	);

	const chatPane = (
		<Paper
			withBorder={true}
			p={isCompact ? "xs" : "md"}
			h="100%"
			data-testid="chat-pane"
			{...dropProps}
			style={{
				position: "relative",
				display: "flex",
				flexDirection: "column",
				minHeight: 0,
				minWidth: 0,
				borderRadius:
					isMobile || hideConversationList ? "var(--mantine-radius-md)" : "0 var(--mantine-radius-md) var(--mantine-radius-md) 0",
			}}
		>
			{isFileDragActive ? (
				<Box
					data-testid="chat-file-drop-overlay"
					style={{
						position: "absolute",
						inset: 0,
						zIndex: 5,
						display: "flex",
						alignItems: "center",
						justifyContent: "center",
						borderRadius: "inherit",
						border: "2px dashed var(--mantine-color-primary-5)",
						backgroundColor: "var(--mantine-color-body)",
						opacity: 0.92,
						// Let drag/drop events fall through to the Paper underneath so the overlay never swallows the drop.
						pointerEvents: "none",
					}}
				>
					<Group gap="xs" c="primary">
						<IconUpload size={20} />
						<Text fw={600}>{t("pages.chat.composer.dropToAttach", "Drop files to attach")}</Text>
					</Group>
				</Box>
			) : null}
			<Stack gap={isCompact ? "xs" : "md"} style={{ flex: 1, minHeight: 0 }}>
				{chatPaneHeader}
				<ChatMessageList
					conversation={conversation}
					streamingMessage={streamingMessage}
					timelineEntries={timelineEntries}
					onRegenerate={onRegenerate}
					onBranch={onBranchFromMessage}
					activeRevisionByGroup={activeRevisionByGroup}
					onSelectRevision={onSelectRevision}
					showFeedbackControls={capabilities.showConversationFeedbackControls}
					feedbackByMessageId={feedbackByMessageId}
					pendingFeedbackMessageId={pendingFeedbackMessageId}
					onSubmitFeedback={onSubmitFeedback}
					isLoadingMessages={isLoadingMessages}
					messagesLoadFailed={messagesLoadFailed}
					messagesLoadErrorText={messagesLoadErrorText}
					onRetryLoadMessages={onRetryLoadMessages}
					reasoningEffort={reasoningEffort}
					isWorkSessionConversation={isWorkSessionConversation}
					isPlainConversation={isPlainConversation}
					renderAfterMessage={workflow?.renderAfterMessage}
					showTurnThroughput={showTurnThroughput}
				/>
				{workflow?.composerHeader}
				{isPlainConversation ? (
					<Text size="xs" c="dimmed" data-testid="chat-plain-notice">
						{t(
							"pages.chat.plainMode.notice",
							"Plain chat: no agent, tools or knowledge base. Only your system prompt, if any, is sent.",
						)}
					</Text>
				) : null}
				<ChatInputArea
					availableReasoningEfforts={availableReasoningEfforts}
					capabilities={composerCapabilities}
					contextUsage={contextUsage}
					maxMessageSizeKb={maxMessageSizeKb}
					disabled={inputStatus.chatInputDisabled || workflow?.composerDisabled === true}
					isSending={inputStatus.isSending}
					modelOptions={modelOptions}
					cloudModelOptions={cloudModelOptions}
					modelSelectorDisabled={inputStatus.modelSelectorDisabled}
					agentSelectorDisabled={inputStatus.agentSelectorDisabled}
					sendDisabled={inputStatus.sendDisabled || workflow?.sendDisabled === true}
					selectedModel={selectedModel}
					reasoningEffort={reasoningEffort}
					activeModelToolCapable={activeModelToolCapable}
					activeModelMultimodal={activeModelMultimodal}
					conversationId={selectedConversationId}
					conversationSampling={
						onSetConversationSamplingOptions && conversation
							? {
									// A list summary carries no settings, so they are passed (and Save allowed) only once the full read is here.
									options: selectedConversationLoaded ? conversation.samplingOptions : undefined,
									loaded: selectedConversationLoaded,
									onSave: (samplingOptions) => onSetConversationSamplingOptions(conversation.id, samplingOptions),
								}
							: undefined
					}
					reasoningBudgetSettings={nodeSettings}
					toolsEnabled={toolsEnabled}
					knowledgeBaseEnabled={knowledgeBaseEnabled}
					knowledgeBaseHasDocuments={knowledgeBaseHasDocuments}
					knowledgeCollection={knowledgeCollection}
					agentControlsAvailable={agentControlsAvailable && !isPlainConversation}
					agentModeEnabled={agentModeEnabled && !isPlainConversation}
					conversationAgentBound={conversationAgentBound}
					selectedAgentId={selectedAgentId}
					agentOptions={agentOptions}
					commandOptions={commandOptions}
					attachments={attachments}
					pendingUploads={pendingUploads}
					onUploadFiles={onUploadFiles}
					onRemoveAttachment={onRemoveAttachment}
					onCancel={onCancel}
					answerNowMessageId={answerNowTarget}
					onModelChange={onModelChange}
					onReasoningEffortChange={onReasoningEffortChange}
					onToggleTools={onToggleTools}
					onToggleKnowledgeBase={onToggleKnowledgeBase}
					onSelectAgent={onSelectAgent}
					onSend={onSend}
					workflow={composerWorkflow}
				/>
			</Stack>
		</Paper>
	);

	const notice = disabledNotice ? (
		<Alert color="blue" variant="light" icon={<IconInfoCircle size={16} />} data-testid="chat-capability-notice">
			{disabledNotice}
		</Alert>
	) : null;

	if (isMobile) {
		return (
			<Stack gap="md" h="100%">
				{notice}
				<div style={{ flex: 1, minHeight: isCompact ? COMPACT_CHAT_PANE_MIN_HEIGHT : 0 }}>{chatPane}</div>
				{hideConversationList ? null : (
					<Drawer
						opened={conversationDrawerOpened}
						onClose={closeConversationDrawer}
						position="left"
						size="85%"
						padding={0}
						withCloseButton={true}
						title={t("pages.chat.conversations", "Conversations")}
						// On the `content` section, not the root: Mantine spreads an unknown prop onto the Drawer ROOT, which is a
						// zero-size portal wrapper that Playwright reports as `hidden`, so a visibility wait times out against a
						// drawer that is on screen. Same rule DialogShell applies for every dialog.
						attributes={{ content: { "data-testid": "chat-conversations-drawer" } }}
						// Body padding is 0 so the embedded list controls their own md inset; pad the header inline to match
						// so the drawer title lines up with the search field + conversation rows below it instead of flush-left.
						styles={{ header: { paddingInline: "var(--mantine-spacing-md)" } }}
					>
						{conversationList}
					</Drawer>
				)}
			</Stack>
		);
	}

	return (
		// mih is a floor, not a fixed height (h="100%" above governs normal sizing) — it exists so the two-pane
		// grid doesn't collapse below a usable size, but a flat 620px overflows short/landscape desktop windows.
		// `100%` measures the real frame instead of estimating the chrome above it, so this floor cannot overflow its parent.
		<Stack gap="md" h="100%" mih="min(620px, 100%)">
			{notice}
			<div
				style={{
					position: "relative",
					display: "grid",
					gridTemplateColumns: hideConversationList
						? "minmax(0, 1fr)"
						: conversationListCollapsed
							? "68px minmax(0, 1fr)"
							: "320px minmax(0, 1fr)",
					gridTemplateRows: "minmax(0, 1fr)",
					gap: "var(--mantine-spacing-md)",
					flex: 1,
					minHeight: 0,
					transition: "grid-template-columns 240ms cubic-bezier(0.4, 0, 0.2, 1)",
				}}
			>
				{hideConversationList ? null : conversationList}
				{chatPane}
			</div>
		</Stack>
	);
}
