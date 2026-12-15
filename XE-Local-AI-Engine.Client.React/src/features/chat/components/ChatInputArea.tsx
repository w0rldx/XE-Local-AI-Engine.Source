import { Box, Text, Textarea } from "@mantine/core";
import { useElementSize } from "@mantine/hooks";
import { type DragEvent, useEffect, useMemo, useRef, useState } from "react";
import { useTranslation } from "react-i18next";

import type { AgentOption } from "@/core/agents/models/AgentOption";
import { type ChatUiCapabilities, defaultChatUiCapabilities } from "@/core/chat/models/ChatCapabilityGates";
import { useDeveloperModeStore } from "@/core/dev-tools/stores/DeveloperModeStore";
import { DESKTOP_NAV_MIN_HEIGHT, isCompactViewport } from "@/core/layout/constants/LayoutBreakpoints";
import useWindowDimensions from "@/core/layout/hooks/useWindowDimensions";
import type { ModelOption } from "@/core/models/ModelOption";
import { effectiveReasoningBudget, type ReasoningBudgetSettings } from "@/core/models/ReasoningBudgetDefaults";
import { isImeComposing } from "@/core/ui/models/ImeComposition";
import { usePendingComposerTextStore } from "@/core/ui/stores/PendingComposerTextStore";
import { ChatAttachmentChips } from "@/features/chat/components/ChatAttachmentChips";
import { ChatComposerToolbar } from "@/features/chat/components/ChatInputArea/ChatComposerToolbar";
import { ChatSamplingOptionsDialog, type ConversationSamplingTarget } from "@/features/chat/components/ChatSamplingOptionsDialog";
import { SlashCommandAutocomplete } from "@/features/chat/components/SlashCommandAutocomplete";
import { useComposerToolbarHeight } from "@/features/chat/hooks/useComposerToolbarHeight";
import { isFileDrag } from "@/features/chat/hooks/usePaneFileDrop";
import { useSlashCommandAutocomplete } from "@/features/chat/hooks/useSlashCommandAutocomplete";
import { ATTACHMENT_ACCEPT } from "@/features/chat/models/AttachmentAccept";
import type { ChatAttachment, PendingAttachmentUpload } from "@/features/chat/models/ChatAttachmentModels";
import type {
	ChatWorkflowSlots,
	ContextUsageModel,
	KnowledgeCollectionPicker,
	ReasoningEffort,
} from "@/features/chat/models/ChatModels";
import { turnSamplingOptions } from "@/features/chat/models/ChatSamplingOptions";
import { evaluateComposerSize, toDisplayKb } from "@/features/chat/models/ComposerSizeLimit";
import { fitComposerToolbar } from "@/features/chat/models/ComposerToolbarFit";
import type { ChatCommandOption } from "@/features/chat/models/SlashCommandModels";
import { resolveSlashCommand } from "@/features/chat/models/SlashCommandResolver";
import { useChatSamplingPreferencesStore } from "@/features/chat/stores/ChatSamplingPreferencesStore";

// Before the composer has been measured (the first frame), the context-usage badge is dropped below this window
// width: it is the least essential control and the composer needs the space more on very narrow phones. Once
// measured, fitComposerToolbar decides from the composer's own width. A window too short for the desktop shell (phone
// landscape) drops it too: there its extra toolbar row cost the message list most of the little height it had.
const CONTEXT_USAGE_HIDE_WIDTH = 480;

// Stable empty default for the optional agentOptions prop. A fresh `[]` in the destructuring default allocates a
// new array reference every render, which would defeat referential-equality checks downstream.
const EMPTY_AGENT_OPTIONS: readonly AgentOption[] = [];
// Stable empty defaults for the optional attachment props (same referential-stability reasoning as above).
const EMPTY_ATTACHMENTS: readonly ChatAttachment[] = [];
const EMPTY_PENDING_UPLOADS: readonly PendingAttachmentUpload[] = [];
const EMPTY_COMMAND_OPTIONS: readonly ChatCommandOption[] = [];

// Image accept hint, appended to ATTACHMENT_ACCEPT only when the active model is multimodal (vision-capable via a
// local mmproj projector) — mirrors ATTACHMENT_ACCEPT's role as an OS-dialog nudge, not the authoritative allowlist.
const IMAGE_ATTACHMENT_ACCEPT = ".png,.jpg,.jpeg,.webp,.gif,image/*";

interface ChatInputAreaProps {
	availableReasoningEfforts: ReasoningEffort[];
	capabilities?: ChatUiCapabilities;
	contextUsage?: ContextUsageModel;
	// The node's effective Security:MaxMessageSizeKb. Drives the pre-send size check below; absent (not loaded yet, or
	// a node that omits it) means no pre-check at all — the hub still enforces the cap.
	maxMessageSizeKb?: number;
	disabled?: boolean;
	isSending: boolean;
	modelOptions: ModelOption[];
	// Cloud (Codex) model options forwarded to ModelSelectorCard. Optional; absent hides the cloud section.
	cloudModelOptions?: ModelOption[];
	modelSelectorDisabled?: boolean;
	/** Renders the agent picker read-only (an owner-pinned agent — see ChatScope). ORed with the local conditions. */
	agentSelectorDisabled?: boolean;
	sendDisabled?: boolean;
	selectedModel: string;
	reasoningEffort: ReasoningEffort;
	// Whether the active model advertises the `tools` capability. Combined with the node-wide
	// capability to gate the local-tool controls so a non-tool model never offers them.
	activeModelToolCapable?: boolean;
	// The conversation the composer sends into ("" for a draft without one yet); keys the per-conversation web review mode.
	conversationId?: string;
	// The open conversation's own sampling settings and their save; absent (a draft, a scoped or remote chat), the
	// sampling dialog edits this browser's defaults instead.
	conversationSampling?: ConversationSamplingTarget;
	// The node's stored thinking-budget ladder; unset entries (or no settings yet) fall back to the shipped defaults.
	reasoningBudgetSettings?: ReasoningBudgetSettings;
	toolsEnabled?: boolean;
	// Whether the active model has a local mmproj vision projector. Combined with the node-wide capability
	// (showImageAttachmentControls) to gate whether the composer accepts image attachments — mirrors
	// activeModelToolCapable's role for the local-tool controls.
	activeModelMultimodal?: boolean;
	// Opt-in knowledge-base grounding for plain chat. The toggle renders only when the node ships the
	// knowledge-base surface (capabilities.showKnowledgeBaseControls) and is hidden in agent mode (the agent uses the
	// search_knowledge_base tool instead).
	knowledgeBaseEnabled?: boolean;
	// Whether the node has at least one INDEXED knowledge document (Status Indexed or ChunkCount>0). The KB toggle stays
	// visible whenever the feature is on but is disabled (with a "no documents" tooltip) until there is something to
	// search — grounding on an empty corpus is a no-op. Defaults to true so callers that don't wire it keep it enabled.
	knowledgeBaseHasDocuments?: boolean;
	// The knowledge-collection picker beside the toggle, in plain chat and agent mode, while there is a choice to make.
	knowledgeCollection?: KnowledgeCollectionPicker;
	agentControlsAvailable?: boolean;
	agentModeEnabled?: boolean;
	conversationAgentBound?: boolean;
	selectedAgentId?: string;
	agentOptions?: readonly AgentOption[];
	commandOptions?: readonly ChatCommandOption[];
	// Conversation file attachments. The chip row + paperclip picker only render when the capability gate
	// (showFileAttachmentControls) is on; the handlers are wired from Chat.tsx via useConversationAttachments.
	attachments?: readonly ChatAttachment[];
	pendingUploads?: readonly PendingAttachmentUpload[];
	onUploadFiles?: (files: File[]) => void;
	onRemoveAttachment?: (fileId: string) => void;
	onCancel: () => void;
	// The streaming message "Answer now" targets; undefined hides the button.
	answerNowMessageId?: string;
	onModelChange: (model: string) => void;
	onReasoningEffortChange: (effort: ReasoningEffort) => void;
	onToggleTools?: () => void;
	onToggleKnowledgeBase?: () => void;
	// Single merged agent control: "" => Default Assistant (agent mode off); any other id => enable mode + stamp it.
	onSelectAgent?: (agentId: string) => void;
	// A returned promise defers the draft clear until it RESOLVES; a rejection keeps the draft (see ChatModels).
	onSend: (content: string, effort: ReasoningEffort, model: string) => void | Promise<void>;
	// Chat workflow mode: the picker, the placeholder and the attachment gate. Absent = normal chat, unchanged.
	workflow?: Pick<ChatWorkflowSlots, "selector" | "composerPlaceholder" | "attachmentsDisabledHint">;
}

function isEffortAvailable(effort: ReasoningEffort, availableEfforts: ReasoningEffort[]): boolean {
	return availableEfforts.includes(effort);
}

export function ChatInputArea({
	availableReasoningEfforts,
	capabilities = defaultChatUiCapabilities,
	contextUsage,
	maxMessageSizeKb,
	disabled = false,
	isSending,
	modelOptions,
	cloudModelOptions,
	modelSelectorDisabled = false,
	agentSelectorDisabled: agentSelectorDisabledProp = false,
	sendDisabled: sendDisabledProp = false,
	selectedModel,
	reasoningEffort,
	activeModelToolCapable = false,
	conversationId = "",
	conversationSampling,
	reasoningBudgetSettings,
	toolsEnabled = false,
	activeModelMultimodal = false,
	knowledgeBaseEnabled = false,
	knowledgeBaseHasDocuments = true,
	knowledgeCollection,
	agentControlsAvailable = false,
	agentModeEnabled = false,
	conversationAgentBound = false,
	selectedAgentId = "",
	agentOptions = EMPTY_AGENT_OPTIONS,
	commandOptions = EMPTY_COMMAND_OPTIONS,
	attachments = EMPTY_ATTACHMENTS,
	pendingUploads = EMPTY_PENDING_UPLOADS,
	onUploadFiles,
	onRemoveAttachment,
	onCancel,
	answerNowMessageId,
	onModelChange,
	onReasoningEffortChange,
	onToggleTools,
	onToggleKnowledgeBase,
	onSelectAgent,
	onSend,
	workflow,
}: ChatInputAreaProps) {
	const { t } = useTranslation();
	const [content, setContent] = useState("");
	const [selection, setSelection] = useState({ start: 0, end: 0 });
	const [isComposing, setIsComposing] = useState(false);
	const inputRef = useRef<HTMLTextAreaElement>(null);
	const pendingFocusCaret = useRef<number | null>(null);
	const [samplingDialogOpen, setSamplingDialogOpen] = useState(false);
	// Drag-over highlight for the file drop target (only meaningful when file attachments are enabled).
	const [isDragActive, setDragActive] = useState(false);
	// Read developer mode directly from the global store — avoids prop-drilling through ChatDisplayShell.
	const developerMode = useDeveloperModeStore((state) => state.developerMode);
	const browserSamplingDefaults = useChatSamplingPreferencesStore((state) => state.options);
	// The thinking budget each graded level requests on an enforceable llama.cpp model: the pin that rides the turn
	// (turnSamplingOptions, the send path's rule) replaces the node's ladder on every level.
	const budgetCapableModel = modelOptions.find((option) => option.value === selectedModel)?.isReasoningControllable === true;
	const pinnedBudget = turnSamplingOptions(
		conversationSampling?.options,
		browserSamplingDefaults,
		developerMode,
	)?.reasoningBudgetTokens;
	const reasoningBudgets: Partial<Record<ReasoningEffort, number>> | undefined = budgetCapableModel
		? {
				low: pinnedBudget ?? effectiveReasoningBudget(reasoningBudgetSettings, "low"),
				medium: pinnedBudget ?? effectiveReasoningBudget(reasoningBudgetSettings, "medium"),
				high: pinnedBudget ?? effectiveReasoningBudget(reasoningBudgetSettings, "high"),
			}
		: undefined;
	// Same reasoning for the pending composer text: it is written by a page in another feature (a transcript sent
	// from a transcription session) and arrives across a navigation, so there is no prop path to drill it down.
	const pendingComposerText = usePendingComposerTextStore((state) => state.pendingText);
	const consumePendingComposerText = usePendingComposerTextStore((state) => state.actions.consume);
	const trimmed = content.trim();
	const reasoningEnabled = reasoningEffort !== "none";
	const reasoningMenuDisabled = disabled || isSending || availableReasoningEfforts.length <= 1;
	// Local-tool controls require BOTH the node-wide capability AND the active model advertising the
	// `tools` capability — a model that can't call tools must never be offered them.
	const showLocalToolControls = capabilities.showLocalToolControls && activeModelToolCapable;
	// The knowledge-base grounding toggle shows for plain chat only: agent mode reaches the knowledge base through the
	// search_knowledge_base tool, so an extra inline-grounding toggle there would be redundant and confusing.
	const showKnowledgeBaseControls = capabilities.showKnowledgeBaseControls && !agentModeEnabled;
	// The picker also shows in agent mode, where a hard pick fixes the agent's knowledge tools to that collection. With
	// only DEFAULT listed there is nothing to pick, so the picker stays off the row.
	const knowledgeCollectionPicker =
		capabilities.showKnowledgeBaseControls && knowledgeCollection !== undefined && knowledgeCollection.options.length > 1
			? knowledgeCollection
			: undefined;
	// Pre-send mirror of the node's message-size cap. Measured against `trimmed` — the string the send path actually
	// puts on the wire — so the byte count matches what LocalChatHub.EnsureMessageWithinSizeCap will measure. (A draft
	// that resolves to a slash command sends the command's prompt instead, but such a draft is a few characters long,
	// so this can never raise a FALSE warning; the server still enforces that case.)
	const sizeState = useMemo(() => evaluateComposerSize(trimmed, maxMessageSizeKb), [trimmed, maxMessageSizeKb]);
	const overSizeLimit = sizeState?.overLimit === true;
	const sendDisabled = isSending ? false : disabled || sendDisabledProp || !trimmed || overSizeLimit;
	// Agent selector is disabled while sending, when there are no agents to pick from, or when the owner pinned one.
	const agentSelectorDisabled = agentSelectorDisabledProp || disabled || isSending || agentOptions.length === 0;
	// File attachments are offered only behind the capability gate, with a wired upload handler, and while the
	// composer is interactive (not disabled / mid-send).
	const fileAttachmentsEnabled = capabilities.showFileAttachmentControls && Boolean(onUploadFiles);
	// Image attachments require BOTH the node-wide capability AND the active model advertising a local mmproj
	// vision projector — mirrors showLocalToolControls's per-model gating above.
	const imageAttachmentsEnabled = capabilities.showImageAttachmentControls && activeModelMultimodal && Boolean(onUploadFiles);
	// Either capability lights up the paperclip / chip row / drag-drop surface; the accept string and upload
	// handler still differ per attachment kind via imageAttachmentsEnabled below.
	const attachmentControlsAvailable = fileAttachmentsEnabled || imageAttachmentsEnabled;
	const attachmentAccept = imageAttachmentsEnabled ? `${ATTACHMENT_ACCEPT},${IMAGE_ATTACHMENT_ACCEPT}` : ATTACHMENT_ACCEPT;
	const attachmentsDisabledHint = workflow?.attachmentsDisabledHint;
	// A workflow that refuses attachments blocks adding one (picker, drop) but never removing a chip already there.
	const attachmentControlsDisabled = disabled || isSending || attachmentsDisabledHint !== undefined;
	const attachmentChipsDisabled = disabled || isSending;
	// Voice controls require only the operator-owned node gate (capabilities.showVoiceControls, derived from
	// manifest.Enabled). The leaf components additionally self-gate on the runtime context.
	const showVoiceControls = capabilities.showVoiceControls;
	const { width, height } = useWindowDimensions();
	// The composer's own width, not the toolbar's: the toolbar's contents change with the layout picked here, the
	// composer's width does not, so the choice cannot oscillate. 0 until the first measurement.
	const { ref: composerRef, width: composerWidth } = useElementSize();
	// Whether the web review switch is really on screen: it renders only while the node allows web access, which the
	// switch itself reads, so it reports back rather than the composer budgeting for a switch that is not there.
	const [webReviewShown, setWebReviewShown] = useState(false);
	const contextPercentKnown =
		contextUsage?.usedTokens !== undefined && contextUsage.maxTokens !== undefined && contextUsage.maxTokens > 0;
	const toolbarFit =
		composerWidth > 0
			? fitComposerToolbar(composerWidth, {
					localTools: showLocalToolControls,
					webReview: showLocalToolControls && toolsEnabled && webReviewShown,
					knowledgeBase: showKnowledgeBaseControls,
					knowledgeCollection: knowledgeCollectionPicker !== undefined,
					agentPicker: agentControlsAvailable,
					workflowPicker: workflow?.selector !== undefined,
					attachments: attachmentControlsAvailable,
					samplingOptions: developerMode,
					voice: showVoiceControls,
					answerNow: isSending && answerNowMessageId !== undefined,
					contextProgress: contextUsage ? contextPercentKnown : undefined,
				})
			: undefined;
	const showContextUsage =
		Boolean(contextUsage) &&
		height >= DESKTOP_NAV_MIN_HEIGHT &&
		(toolbarFit ? toolbarFit.showContext : width >= CONTEXT_USAGE_HIDE_WIDTH);
	// A phone (or a phone in landscape) folds the secondary toolbar controls and starts the input at one row, so the
	// message list keeps the height. A composer too narrow for the full row (a desktop window with both side panes
	// open) gives up the context readout, then Send's label, and only then folds the same controls, keeping its input
	// height throughout.
	const compactViewport = isCompactViewport(width, height);
	const compact = compactViewport || toolbarFit?.compact === true;
	const labelledSend = !compactViewport && toolbarFit?.labelledSend !== false;
	const labelledPickers = !compactViewport && toolbarFit?.labelledPickers === true;
	const autocomplete = useSlashCommandAutocomplete({
		content,
		selectionStart: selection.start,
		selectionEnd: selection.end,
		interactive: !disabled && !isSending,
		isComposing,
		options: commandOptions,
		onSelect: (option) => {
			const canonical = `/${option.name}`;
			setContent(canonical);
			setSelection({ start: canonical.length, end: canonical.length });
			pendingFocusCaret.current = canonical.length;
		},
	});

	// Drains whatever another page staged for the composer. `consume` empties the store, so a remount of this
	// component cannot insert the same text a second time; an existing draft keeps exactly one space between it and
	// the appended text.
	useEffect(() => {
		if (pendingComposerText.length === 0) {
			return;
		}
		const staged = consumePendingComposerText();
		if (staged.length === 0) {
			return;
		}
		setContent((current) => {
			const draft = current.trimEnd();
			return draft.length === 0 ? staged : `${draft} ${staged}`;
		});
	}, [pendingComposerText, consumePendingComposerText]);

	useEffect(() => {
		const caret = pendingFocusCaret.current;
		if (caret === null || content.length !== caret) {
			return;
		}
		pendingFocusCaret.current = null;
		inputRef.current?.focus();
		inputRef.current?.setSelectionRange(caret, caret);
	}, [content]);

	const { toolbarRef, composerStyles } = useComposerToolbarHeight();

	const handlePickFiles = (files: File[] | null): void => {
		if (files && files.length > 0) {
			onUploadFiles?.(files);
		}
	};

	const handleDragOver = (event: DragEvent<HTMLDivElement>): void => {
		if (!attachmentControlsAvailable || attachmentControlsDisabled || !isFileDrag(event)) {
			return;
		}
		// Stop the event reaching the chat-pane-level drop zone (ChatDisplayShell), which only keeps the pane from raising
		// its overlay from here: one already up from crossing the pane stays up until the drop or until the drag leaves
		// the pane. handleDrop stops its own event so a drop on the composer uploads once, not also through the pane.
		event.stopPropagation();
		event.preventDefault();
		setDragActive(true);
	};

	// Bubbles on purpose: the pane's overlay can already be up, and only its own leave handler can take it down when the
	// drag exits the window through the composer.
	const handleDragLeave = (): void => {
		setDragActive(false);
	};

	const handleDrop = (event: DragEvent<HTMLDivElement>): void => {
		if (!attachmentControlsAvailable || attachmentControlsDisabled || !isFileDrag(event)) {
			return;
		}
		event.stopPropagation();
		event.preventDefault();
		setDragActive(false);
		const files = Array.from(event.dataTransfer.files);
		if (files.length > 0) {
			onUploadFiles?.(files);
		}
	};

	const submit = (): void => {
		// Gate the Enter/submit path on the SAME conditions that disable the Send button. The button
		// respects `sendDisabled`, but the Textarea's onKeyDown calls submit() directly — so without this guard the
		// keyboard path bypasses `sendDisabledProp` (selected-conversation still loading, remote view-only thread)
		// and can fire a send the button would have refused.
		if (!trimmed || disabled || sendDisabledProp || isSending || overSizeLimit) {
			return;
		}

		const safeEffort = isEffortAvailable(reasoningEffort, availableReasoningEfforts)
			? reasoningEffort
			: (availableReasoningEfforts[0] ?? "none");
		const command = resolveSlashCommand(trimmed, commandOptions);
		const clearDraft = (): void => {
			setContent("");
			setSelection({ start: 0, end: 0 });
		};
		const sent = onSend(command?.prompt ?? trimmed, safeEffort, selectedModel);
		// An embedded composer posts over REST and hands back the in-flight promise: hold the draft until the post is
		// accepted so a rejected follow-up (an over-cap 400, a 409) is still on screen to retry. `/chat` returns void
		// and clears synchronously, exactly as before.
		if (sent instanceof Promise) {
			sent.then(clearDraft, () => undefined);
			return;
		}
		clearDraft();
	};

	const toolbar = (
		<ChatComposerToolbar
			toolbarRef={toolbarRef}
			compact={compact}
			labelledSend={labelledSend}
			labelledPickers={labelledPickers}
			onWebReviewShownChange={setWebReviewShown}
			disabled={disabled}
			isSending={isSending}
			modelOptions={modelOptions}
			cloudModelOptions={cloudModelOptions}
			selectedModel={selectedModel}
			modelSelectorDisabled={modelSelectorDisabled}
			onModelChange={onModelChange}
			availableReasoningEfforts={availableReasoningEfforts}
			reasoningEffort={reasoningEffort}
			reasoningEnabled={reasoningEnabled}
			reasoningMenuDisabled={reasoningMenuDisabled}
			reasoningBudgets={reasoningBudgets}
			onReasoningEffortChange={onReasoningEffortChange}
			showLocalToolControls={showLocalToolControls}
			conversationId={conversationId}
			toolsEnabled={toolsEnabled}
			onToggleTools={onToggleTools}
			showKnowledgeBaseControls={showKnowledgeBaseControls}
			knowledgeBaseEnabled={knowledgeBaseEnabled}
			knowledgeBaseHasDocuments={knowledgeBaseHasDocuments}
			onToggleKnowledgeBase={onToggleKnowledgeBase}
			knowledgeCollection={knowledgeCollectionPicker}
			agentControlsAvailable={agentControlsAvailable}
			agentOptions={agentOptions}
			agentModeEnabled={agentModeEnabled}
			conversationAgentBound={conversationAgentBound}
			selectedAgentId={selectedAgentId}
			agentSelectorDisabled={agentSelectorDisabled}
			onSelectAgent={onSelectAgent}
			workflowSelector={workflow?.selector}
			attachmentControlsAvailable={attachmentControlsAvailable}
			attachmentControlsDisabled={attachmentControlsDisabled}
			attachmentAccept={attachmentAccept}
			onPickFiles={handlePickFiles}
			showSamplingOptions={developerMode}
			onOpenSamplingOptions={() => setSamplingDialogOpen(true)}
			showVoiceControls={showVoiceControls}
			showContextUsage={showContextUsage}
			contextUsage={contextUsage}
			sendDisabled={sendDisabled}
			answerNowMessageId={answerNowMessageId}
			onCancel={onCancel}
			onSubmit={submit}
		/>
	);

	return (
		<Box
			ref={composerRef}
			data-testid="chat-input-area"
			onDragOver={attachmentControlsAvailable ? handleDragOver : undefined}
			onDragLeave={attachmentControlsAvailable ? handleDragLeave : undefined}
			onDrop={attachmentControlsAvailable ? handleDrop : undefined}
			style={
				isDragActive
					? { outline: "2px dashed var(--mantine-color-primary-5)", outlineOffset: 4, borderRadius: "var(--mantine-radius-md)" }
					: undefined
			}
		>
			{developerMode ? (
				<ChatSamplingOptionsDialog
					modelOptions={modelOptions}
					opened={samplingDialogOpen}
					onClose={() => setSamplingDialogOpen(false)}
					conversation={conversationSampling}
					maxContextTokens={contextUsage?.maxTokens}
					/* The cloud sections of the model picker are the same list the model-selection hook resolves the
					   selection against, so membership here needs no extra prop threaded down. */
					cloudModelSelected={cloudModelOptions?.some((option) => option.value === selectedModel) === true}
					reasoningBudgetSupported={budgetCapableModel}
				/>
			) : null}
			{attachmentControlsAvailable ? (
				<ChatAttachmentChips
					attachments={[...attachments]}
					pendingUploads={[...pendingUploads]}
					onRemove={onRemoveAttachment ?? (() => undefined)}
					disabled={attachmentChipsDisabled}
				/>
			) : null}
			{attachmentControlsAvailable && attachmentsDisabledHint && attachments.length > 0 ? (
				<Text size="xs" c="dimmed" mb={4} data-testid="chat-attachments-disabled-hint">
					{attachmentsDisabledHint}
				</Text>
			) : null}
			{/* Size pre-check notice. One row covers both states: a dimmed readout once the draft passes 80% of the cap,
			    turning into the red over-limit sentence past it. It sits above the input (beside the attachment chips)
			    rather than in the bottomSection toolbar — that one-row toolbar has no width to spare, and the
			    over-limit sentence needs a full line to stay legible. Same tabular-nums readout style as the
			    context-usage badge, and the same <output aria-live> so a screen reader hears the state change. */}
			{sizeState ? (
				<output
					aria-live="polite"
					data-testid="composer-size-notice"
					style={{ display: "block", marginBottom: 4, textAlign: "right" }}
				>
					<Text component="span" size="xs" c={overSizeLimit ? "red" : "dimmed"} style={{ fontVariantNumeric: "tabular-nums" }}>
						{overSizeLimit
							? t(
									"pages.chat.composer.size.overLimit",
									"This message is {{used}} KiB — over the {{limit}} KiB limit for a single message. Shorten it, or attach the text as a file.",
									{ used: toDisplayKb(sizeState.bytes), limit: toDisplayKb(sizeState.limitBytes) },
								)
							: t("pages.chat.composer.size.usage", "{{used}} KiB / {{limit}} KiB", {
									used: toDisplayKb(sizeState.bytes),
									limit: toDisplayKb(sizeState.limitBytes),
								})}
					</Text>
				</output>
			) : null}
			<SlashCommandAutocomplete
				store={autocomplete.combobox}
				options={autocomplete.matches}
				activeDescendantId={autocomplete.activeDescendantId}
				onSelect={autocomplete.select}
				target={
					<Textarea
						ref={inputRef}
						data-testid="chat-input"
						placeholder={workflow?.composerPlaceholder ?? t("pages.chat.inputPlaceholder", "Type your message")}
						// The placeholder is the only visible naming of the composer, and a placeholder is not an
						// accessible name — it disappears the moment there is a draft. Same string, as a real name.
						aria-label={t("pages.chat.inputPlaceholder", "Type your message")}
						value={content}
						onChange={(event) => {
							const target = event.currentTarget;
							setContent(target.value);
							setSelection({ start: target.selectionStart, end: target.selectionEnd });
						}}
						onSelect={(event) =>
							setSelection({ start: event.currentTarget.selectionStart, end: event.currentTarget.selectionEnd })
						}
						onClick={(event) =>
							setSelection({ start: event.currentTarget.selectionStart, end: event.currentTarget.selectionEnd })
						}
						onKeyUp={(event) =>
							setSelection({ start: event.currentTarget.selectionStart, end: event.currentTarget.selectionEnd })
						}
						onCompositionStart={() => setIsComposing(true)}
						onCompositionEnd={(event) => {
							setIsComposing(false);
							setSelection({ start: event.currentTarget.selectionStart, end: event.currentTarget.selectionEnd });
						}}
						onKeyDown={(event) => {
							if (autocomplete.onKeyDown(event)) {
								return;
							}
							if (event.key === "Enter" && !event.shiftKey) {
								if (isImeComposing(event) || isComposing) {
									return;
								}
								event.preventDefault();
								submit();
							}
						}}
						autosize={true}
						minRows={compactViewport ? 1 : 2}
						maxRows={compactViewport ? 4 : 8}
						radius="md"
						// Read-only, not disabled, while a reply streams: disabling the focused textarea drops focus to
						// the page body. `submit` refuses while sending, so the draft cannot be sent twice.
						disabled={disabled}
						readOnly={isSending}
						bottomSection={toolbar}
						styles={composerStyles}
					/>
				}
			/>
		</Box>
	);
}
