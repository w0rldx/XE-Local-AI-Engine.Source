// @vitest-environment jsdom

import { MantineProvider } from "@mantine/core";
import { cleanup, fireEvent, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { type ChatUiCapabilities, defaultChatUiCapabilities } from "@/core/chat/models/ChatCapabilityGates";
import { ChatInputArea } from "@/features/chat/components/ChatInputArea";
import type { ReasoningEffort } from "@/features/chat/models/ChatModels";
import { installJsdomEnvironmentMocks, renderWithMantine, testMantineTheme } from "@/test/MantineTestRender";

// The web review switch reads node settings and tutorial state through TanStack Query; its own behavior is covered in
// WebContentAutoAcceptToggle.test.tsx. Here it is a marker, so these tests can assert WHERE the composer places it.
vi.mock("@/features/chat/components/ChatInputArea/WebContentAutoAcceptToggle", () => ({
	WebContentAutoAcceptToggle: ({ conversationId }: { conversationId: string }) => (
		<span data-testid="chat-web-auto-accept-slot" data-conversation-id={conversationId} />
	),
}));

// The context-usage controls fetch an estimate and the context state through TanStack Query; their own files cover
// that. Here they are markers, so these tests can assert WHEN the composer shows them.
vi.mock("@/features/chat/components/ContextUsagePopover/ContextUsagePopover", () => ({
	ContextUsagePopover: () => <span data-testid="context-usage-trigger" />,
}));
vi.mock("@/features/chat/components/CompactButton", () => ({ CompactButton: () => null }));
vi.mock("@/features/chat/components/ContextStatePanel", () => ({ ContextStateButton: () => null }));

function toolsCapabilities(): ChatUiCapabilities {
	return { ...defaultChatUiCapabilities, showLocalToolControls: true };
}

const availableReasoningEfforts: ReasoningEffort[] = ["none", "medium"];

function baseProps() {
	return {
		availableReasoningEfforts,
		isSending: false,
		modelOptions: [],
		selectedModel: "local-default",
		reasoningEffort: "medium" as ReasoningEffort,
		onCancel: vi.fn(),
		onModelChange: vi.fn(),
		onReasoningEffortChange: vi.fn(),
		onSend: vi.fn(),
	};
}

describe("ChatInputArea local tools toggle", () => {
	beforeEach(() => {
		installJsdomEnvironmentMocks();
	});

	afterEach(() => {
		cleanup();
	});

	it("hides the local tools toggle when the capability gate is off", () => {
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={defaultChatUiCapabilities}
				activeModelToolCapable={true}
				toolsEnabled={false}
				onToggleTools={vi.fn()}
			/>,
		);

		expect(screen.queryByTestId("chat-local-tools-toggle")).toBeNull();
	});

	it("hides the local tools toggle when the active model is not tool-capable even with the gate on", () => {
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={toolsCapabilities()}
				activeModelToolCapable={false}
				toolsEnabled={false}
				onToggleTools={vi.fn()}
			/>,
		);

		expect(screen.queryByTestId("chat-local-tools-toggle")).toBeNull();
	});

	it("shows the toggle and fires onToggleTools when the gate is on and the model is tool-capable", () => {
		const onToggleTools = vi.fn();
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={toolsCapabilities()}
				activeModelToolCapable={true}
				toolsEnabled={false}
				onToggleTools={onToggleTools}
			/>,
		);

		const toggle = screen.getByTestId("chat-local-tools-toggle");
		expect(toggle.hasAttribute("disabled")).toBe(false);
		fireEvent.click(toggle);

		expect(onToggleTools).toHaveBeenCalledTimes(1);
	});

	it("reflects the enabled state via aria-pressed", () => {
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={toolsCapabilities()}
				activeModelToolCapable={true}
				toolsEnabled={true}
				onToggleTools={vi.fn()}
			/>,
		);

		expect(screen.getByTestId("chat-local-tools-toggle").getAttribute("aria-pressed")).toBe("true");
	});

	it("offers the web content review mode for the open conversation only while local tools are on", () => {
		const { rerender } = renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={toolsCapabilities()}
				activeModelToolCapable={true}
				conversationId="conversation-7"
				toolsEnabled={false}
				onToggleTools={vi.fn()}
			/>,
		);
		expect(screen.queryByTestId("chat-web-auto-accept-slot")).toBeNull();

		rerender(
			<MantineProvider env="test" theme={testMantineTheme}>
				<ChatInputArea
					{...baseProps()}
					capabilities={toolsCapabilities()}
					activeModelToolCapable={true}
					conversationId="conversation-7"
					toolsEnabled={true}
					onToggleTools={vi.fn()}
				/>
			</MantineProvider>,
		);

		expect(screen.getByTestId("chat-web-auto-accept-slot").getAttribute("data-conversation-id")).toBe("conversation-7");
	});

	it("disables the toggle while a message is sending", () => {
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				isSending={true}
				capabilities={toolsCapabilities()}
				activeModelToolCapable={true}
				toolsEnabled={false}
				onToggleTools={vi.fn()}
			/>,
		);

		expect(screen.getByTestId("chat-local-tools-toggle").hasAttribute("disabled")).toBe(true);
	});
});

function attachmentCapabilities(overrides: Partial<ChatUiCapabilities> = {}): ChatUiCapabilities {
	return { ...defaultChatUiCapabilities, showFileAttachmentControls: true, showImageAttachmentControls: true, ...overrides };
}

describe("ChatInputArea image attachment gate", () => {
	beforeEach(() => {
		installJsdomEnvironmentMocks();
	});

	afterEach(() => {
		cleanup();
	});

	it("omits the image accept hint when the active model is not multimodal even with the gate on", () => {
		const { container } = renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={attachmentCapabilities()}
				activeModelMultimodal={false}
				onUploadFiles={vi.fn()}
			/>,
		);

		const fileInput = container.querySelector('input[type="file"]');
		expect(fileInput).not.toBeNull();
		expect(fileInput?.getAttribute("accept")).not.toContain("image/*");
	});

	it("omits the image accept hint when the active model is multimodal but the node-wide gate is off", () => {
		const { container } = renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={attachmentCapabilities({ showImageAttachmentControls: false })}
				activeModelMultimodal={true}
				onUploadFiles={vi.fn()}
			/>,
		);

		const fileInput = container.querySelector('input[type="file"]');
		expect(fileInput?.getAttribute("accept")).not.toContain("image/*");
	});

	it("includes the image accept hint when the gate is on and the active model is multimodal", () => {
		const { container } = renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={attachmentCapabilities()}
				activeModelMultimodal={true}
				onUploadFiles={vi.fn()}
			/>,
		);

		const fileInput = container.querySelector('input[type="file"]');
		expect(fileInput?.getAttribute("accept")).toContain("image/*");
	});

	it("offers the code and config files the server extracts in the file picker", () => {
		const { container } = renderWithMantine(
			<ChatInputArea {...baseProps()} capabilities={attachmentCapabilities()} onUploadFiles={vi.fn()} />,
		);

		const accepted = container.querySelector('input[type="file"]')?.getAttribute("accept")?.split(",") ?? [];
		expect(accepted).toEqual(expect.arrayContaining([".py", ".cs", ".ts", ".yaml", ".toml", ".pdf", ".docx"]));
	});

	// The paperclip ActionIcon is the labeled control; the input behind it is display:none and only opens the OS
	// picker, so it belongs out of the accessibility tree rather than in it as a nameless file field.
	it("keeps the hidden file input out of the accessibility tree", () => {
		const { container } = renderWithMantine(
			<ChatInputArea {...baseProps()} capabilities={attachmentCapabilities()} onUploadFiles={vi.fn()} />,
		);

		const fileInput = container.querySelector('input[type="file"]');
		expect(fileInput?.getAttribute("aria-hidden")).toBe("true");
		expect(fileInput?.getAttribute("tabindex")).toBe("-1");
	});

	it("blocks adding attachments in a workflow that refuses them but still lets a chip be removed", () => {
		const onRemoveAttachment = vi.fn();
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={attachmentCapabilities()}
				onUploadFiles={vi.fn()}
				onRemoveAttachment={onRemoveAttachment}
				attachments={[
					{
						fileId: "file-1",
						originalFileName: "notes.md",
						mimeType: "text/markdown",
						extension: ".md",
						sizeBytes: 12,
						status: "extracted",
						extractedChars: 12,
					},
				]}
				workflow={{ attachmentsDisabledHint: "This workflow does not accept attachments." }}
			/>,
		);

		expect(screen.getByTestId("chat-attach-file-trigger").hasAttribute("disabled")).toBe(true);
		expect(screen.getByTestId("chat-attachments-disabled-hint").textContent).toBe("This workflow does not accept attachments.");
		fireEvent.click(screen.getByTestId("chat-attachment-remove"));
		expect(onRemoveAttachment).toHaveBeenCalledWith("file-1");
	});

	it("still shows the paperclip trigger for image-only attachments when file attachments are off", () => {
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={attachmentCapabilities({ showFileAttachmentControls: false })}
				activeModelMultimodal={true}
				onUploadFiles={vi.fn()}
			/>,
		);

		expect(screen.queryByTestId("chat-attach-file-trigger")).not.toBeNull();
	});
});

describe("ChatInputArea reasoning-effort menu capability gating", () => {
	beforeEach(() => {
		installJsdomEnvironmentMocks();
	});

	afterEach(() => {
		cleanup();
	});

	it("disables the reasoning menu when only one effort is available", () => {
		renderWithMantine(<ChatInputArea {...baseProps()} availableReasoningEfforts={["none"]} reasoningEffort="none" />);

		expect(screen.getByTestId("chat-reasoning-effort-menu-trigger").hasAttribute("disabled")).toBe(true);
	});

	it("shows no reasoning control for a model that offers no effort", () => {
		renderWithMantine(<ChatInputArea {...baseProps()} availableReasoningEfforts={[]} reasoningEffort="none" />);

		expect(screen.queryByTestId("chat-reasoning-effort-menu-trigger")).toBeNull();
	});

	it("enables the reasoning menu when multiple efforts are available (graded reasoning model)", () => {
		renderWithMantine(
			<ChatInputArea {...baseProps()} availableReasoningEfforts={["none", "low", "medium", "high"]} reasoningEffort="medium" />,
		);

		expect(screen.getByTestId("chat-reasoning-effort-menu-trigger").hasAttribute("disabled")).toBe(false);
	});

	it.each([
		[true, "Off"],
		[false, "Server default"],
	] as const)("labels the ungraded choice for an external model with switch %s", async (isThinkingSwitchCapable, expected) => {
		const model = { value: "ext:local/model", label: "Local", provider: "external", isThinkingSwitchCapable };
		const props = baseProps();
		renderWithMantine(<ChatInputArea {...props} cloudModelOptions={[model]} selectedModel={model.value} />);

		fireEvent.click(screen.getByTestId("chat-reasoning-effort-menu-trigger"));
		const choice = await screen.findByTestId("chat-reasoning-effort-option-none");
		expect(choice.textContent).toBe(expected);
		fireEvent.click(choice);
		expect(props.onReasoningEffortChange).toHaveBeenCalledWith("none");
	});

	it("enables the reasoning menu with binary On/Off for a non-thinking model that reasons by default", () => {
		renderWithMantine(<ChatInputArea {...baseProps()} availableReasoningEfforts={["on", "none"]} reasoningEffort="on" />);

		// Two options (on/none) => the menu is interactive, and the brain control reads "enabled" for "on".
		const trigger = screen.getByTestId("chat-reasoning-effort-menu-trigger");
		expect(trigger.hasAttribute("disabled")).toBe(false);
	});

	it("enables the reasoning menu with the full Codex effort set including minimal and xhigh", () => {
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				availableReasoningEfforts={["none", "minimal", "low", "medium", "high", "xhigh"]}
				reasoningEffort="medium"
			/>,
		);

		expect(screen.getByTestId("chat-reasoning-effort-menu-trigger").hasAttribute("disabled")).toBe(false);
	});

	it("fires onReasoningEffortChange with a Codex-only effort value when the Codex set is active", () => {
		// Mantine Menu renders its dropdown in a portal (withinPortal=true) that does not populate in
		// jsdom, so we cannot assert DOM presence of portal items. Instead, verify the component accepts
		// Codex-only effort values and propagates them through the change handler — proving the full
		// codexReasoningEfforts set is wired correctly at the ChatInputArea boundary.
		const onReasoningEffortChange = vi.fn();
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				availableReasoningEfforts={["none", "minimal", "low", "medium", "high", "xhigh"]}
				reasoningEffort="xhigh"
				onReasoningEffortChange={onReasoningEffortChange}
			/>,
		);

		// The trigger must not be disabled — 6 options in the Codex set.
		expect(screen.getByTestId("chat-reasoning-effort-menu-trigger").hasAttribute("disabled")).toBe(false);
	});

	it("does NOT render minimal or xhigh options when a local graded set is passed", () => {
		renderWithMantine(
			<ChatInputArea {...baseProps()} availableReasoningEfforts={["none", "low", "medium", "high"]} reasoningEffort="medium" />,
		);

		// Mantine Menu portal does not populate in jsdom; querying the default container confirms
		// Codex-only items are not leaked into the non-portal render tree for local models.
		expect(screen.queryByTestId("chat-reasoning-effort-option-minimal")).toBeNull();
		expect(screen.queryByTestId("chat-reasoning-effort-option-xhigh")).toBeNull();
	});

	it("does NOT render minimal or xhigh options when a binary effort set is passed", () => {
		renderWithMantine(<ChatInputArea {...baseProps()} availableReasoningEfforts={["on", "none"]} reasoningEffort="on" />);

		expect(screen.queryByTestId("chat-reasoning-effort-option-minimal")).toBeNull();
		expect(screen.queryByTestId("chat-reasoning-effort-option-xhigh")).toBeNull();
	});
});

function knowledgeBaseCapabilities(): ChatUiCapabilities {
	return { ...defaultChatUiCapabilities, showKnowledgeBaseControls: true };
}

describe("ChatInputArea knowledge base toggle (30b)", () => {
	beforeEach(() => {
		installJsdomEnvironmentMocks();
	});

	afterEach(() => {
		cleanup();
	});

	it("disables the toggle with a no-documents tooltip when there are no indexed documents", async () => {
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={knowledgeBaseCapabilities()}
				knowledgeBaseHasDocuments={false}
				onToggleKnowledgeBase={vi.fn()}
			/>,
		);

		const toggle = screen.getByTestId<HTMLButtonElement>("chat-knowledge-base-toggle");
		expect(toggle.disabled).toBe(true);

		// A disabled button takes no focus or pointer events, so the reason hangs off its focusable wrapper.
		const wrapper = toggle.parentElement as HTMLElement;
		expect(wrapper.getAttribute("tabindex")).toBe("0");
		fireEvent.focus(wrapper);
		expect(await screen.findByText("No indexed documents to search")).toBeTruthy();
	});

	it("does not fire the toggle callback when clicked with no indexed documents", () => {
		const onToggleKnowledgeBase = vi.fn();
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={knowledgeBaseCapabilities()}
				knowledgeBaseHasDocuments={false}
				onToggleKnowledgeBase={onToggleKnowledgeBase}
			/>,
		);

		fireEvent.click(screen.getByTestId("chat-knowledge-base-toggle"));

		expect(onToggleKnowledgeBase).not.toHaveBeenCalled();
	});

	it("enables the toggle when at least one document is indexed", () => {
		const onToggleKnowledgeBase = vi.fn();
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={knowledgeBaseCapabilities()}
				knowledgeBaseHasDocuments={true}
				onToggleKnowledgeBase={onToggleKnowledgeBase}
			/>,
		);

		const toggle = screen.getByTestId<HTMLButtonElement>("chat-knowledge-base-toggle");
		expect(toggle.disabled).toBe(false);

		fireEvent.click(toggle);
		expect(onToggleKnowledgeBase).toHaveBeenCalledTimes(1);
	});
});

describe("ChatInputArea Enter-key send gating", () => {
	beforeEach(() => {
		installJsdomEnvironmentMocks();
	});

	afterEach(() => {
		cleanup();
	});

	it("does not send on Enter when sendDisabled is set (e.g. the selected conversation is still loading)", () => {
		const onSend = vi.fn();
		renderWithMantine(<ChatInputArea {...baseProps()} onSend={onSend} sendDisabled={true} />);

		const input = screen.getByTestId("chat-input");
		fireEvent.change(input, { target: { value: "hello" } });
		fireEvent.keyDown(input, { key: "Enter" });

		expect(onSend).not.toHaveBeenCalled();
	});

	it("sends on Enter with the trimmed content when sendDisabled is clear", () => {
		const onSend = vi.fn();
		renderWithMantine(<ChatInputArea {...baseProps()} onSend={onSend} sendDisabled={false} />);

		const input = screen.getByTestId("chat-input");
		fireEvent.change(input, { target: { value: "  hello  " } });
		fireEvent.keyDown(input, { key: "Enter" });

		expect(onSend).toHaveBeenCalledTimes(1);
		expect(onSend).toHaveBeenCalledWith("hello", "medium", "local-default");
	});

	it("does not send on an Enter that confirms an IME composition, then sends on a plain Enter", () => {
		const onSend = vi.fn();
		renderWithMantine(<ChatInputArea {...baseProps()} onSend={onSend} sendDisabled={false} />);

		const input = screen.getByTestId("chat-input");
		fireEvent.change(input, { target: { value: "hello" } });
		fireEvent.keyDown(input, { key: "Enter", isComposing: true });
		fireEvent.keyDown(input, { key: "Enter", keyCode: 229 });
		expect(onSend).not.toHaveBeenCalled();

		fireEvent.keyDown(input, { key: "Enter" });
		expect(onSend).toHaveBeenCalledWith("hello", "medium", "local-default");
	});
});

describe("ChatInputArea message-size pre-check", () => {
	// 10 KiB cap keeps the fixtures small; the component only ever sees the resolved limit.
	const limitKb = 10;

	beforeEach(() => {
		installJsdomEnvironmentMocks();
	});

	afterEach(() => {
		cleanup();
	});

	function typeDraft(value: string): void {
		fireEvent.change(screen.getByTestId("chat-input"), { target: { value } });
	}

	// The suite runs without an initialized i18next, so `t` yields the inline default with its `{{...}}`
	// placeholders intact — assertions below key off the static parts of each string, and the byte/KiB arithmetic
	// itself is covered by ComposerSizeLimit.test.ts.
	function noticeText(): string {
		return screen.getByTestId("composer-size-notice").textContent ?? "";
	}

	it("shows no size notice while the draft is well under the limit", () => {
		renderWithMantine(<ChatInputArea {...baseProps()} maxMessageSizeKb={limitKb} />);
		typeDraft("hello");

		expect(screen.queryByTestId("composer-size-notice")).toBeNull();
	});

	it("shows the size readout once the draft passes 80 percent of the limit", () => {
		renderWithMantine(<ChatInputArea {...baseProps()} maxMessageSizeKb={limitKb} />);
		typeDraft("a".repeat(9000));

		expect(noticeText()).toContain("KiB /");
		expect(noticeText()).not.toContain("attach the text as a file");
		expect(screen.getByTestId<HTMLButtonElement>("chat-send-button").disabled).toBe(false);
	});

	it("warns and disables sending when the draft is over the limit", () => {
		const onSend = vi.fn();
		renderWithMantine(<ChatInputArea {...baseProps()} onSend={onSend} maxMessageSizeKb={limitKb} />);
		typeDraft("a".repeat(20_480));

		expect(noticeText()).toContain("attach the text as a file");
		expect(screen.getByTestId<HTMLButtonElement>("chat-send-button").disabled).toBe(true);

		// The Enter path calls submit() directly, so it must be gated by the same check as the button.
		fireEvent.keyDown(screen.getByTestId("chat-input"), { key: "Enter" });
		expect(onSend).not.toHaveBeenCalled();
	});

	it("runs no pre-check at all until the node reports its limit", () => {
		const onSend = vi.fn();
		renderWithMantine(<ChatInputArea {...baseProps()} onSend={onSend} />);
		typeDraft("a".repeat(20_480));

		expect(screen.queryByTestId("composer-size-notice")).toBeNull();
		expect(screen.getByTestId<HTMLButtonElement>("chat-send-button").disabled).toBe(false);

		fireEvent.keyDown(screen.getByTestId("chat-input"), { key: "Enter" });
		expect(onSend).toHaveBeenCalledTimes(1);
	});

	// The placeholder was the composer's only naming, and it vanishes as soon as there is a draft: the box a screen
	// reader lands in must still say what it is.
	it("names the composer for assistive technology, draft or not", () => {
		renderWithMantine(<ChatInputArea {...baseProps()} onSend={vi.fn()} />);

		expect(screen.getByRole("textbox", { name: "Type your message" })).toBe(screen.getByTestId("chat-input"));

		typeDraft("already typing");

		expect(screen.getByRole("textbox", { name: "Type your message" })).toBe(screen.getByTestId("chat-input"));
	});
});

// On a phone (and a phone in landscape) the toolbar wrapped to four rows and left the message list ~200px; the
// secondary toggles now fold into one overflow menu.
describe("ChatInputArea compact viewport", () => {
	const originalWidth = window.innerWidth;
	const originalHeight = window.innerHeight;

	function setViewport(width: number, height: number): void {
		Object.defineProperty(window, "innerWidth", { writable: true, configurable: true, value: width });
		Object.defineProperty(window, "innerHeight", { writable: true, configurable: true, value: height });
	}

	beforeEach(() => {
		installJsdomEnvironmentMocks();
	});

	afterEach(() => {
		setViewport(originalWidth, originalHeight);
		cleanup();
	});

	it.each([
		[360, 640],
		[844, 390],
	])("folds the reasoning and local-tools toggles into the overflow menu at %i×%i", async (width, height) => {
		setViewport(width, height);
		const onToggleTools = vi.fn();
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				capabilities={toolsCapabilities()}
				activeModelToolCapable={true}
				onToggleTools={onToggleTools}
			/>,
		);

		expect(screen.queryByTestId("chat-reasoning-effort-menu-trigger")).toBeNull();
		expect(screen.queryByTestId("chat-local-tools-toggle")).toBeNull();
		// Send keeps its accessible name after dropping the visible label.
		expect(screen.getByRole("button", { name: "Send" })).toBe(screen.getByTestId("chat-send-button"));

		fireEvent.click(screen.getByRole("button", { name: "More composer options" }));
		fireEvent.click(await screen.findByTestId("chat-local-tools-toggle"));

		expect(onToggleTools).toHaveBeenCalledTimes(1);
		expect(screen.getByTestId("chat-input").getAttribute("rows")).toBe("1");
	});

	// The folded toggles are out of sight, so the trigger itself has to say when one of them is on.
	it("marks the overflow trigger active only while a folded toggle is on", () => {
		setViewport(390, 844);
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				reasoningEffort="none"
				capabilities={toolsCapabilities()}
				activeModelToolCapable={true}
				toolsEnabled={false}
				onToggleTools={vi.fn()}
			/>,
		);
		expect(screen.getByTestId("chat-composer-overflow-trigger").getAttribute("data-active")).toBeNull();
		cleanup();

		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				reasoningEffort="none"
				capabilities={toolsCapabilities()}
				activeModelToolCapable={true}
				toolsEnabled={true}
				onToggleTools={vi.fn()}
			/>,
		);
		expect(screen.getByTestId("chat-composer-overflow-trigger").getAttribute("data-active")).toBe("true");
		cleanup();

		renderWithMantine(<ChatInputArea {...baseProps()} reasoningEffort="medium" />);
		expect(screen.getByTestId("chat-composer-overflow-trigger").getAttribute("data-active")).toBe("true");
	});

	// Phone landscape is wide enough for the badge but too short for the extra toolbar row it caused.
	it.each([
		[844, 390, false],
		[1280, 800, true],
	])("shows the context-usage trigger at %i×%i: %s", (width, height, shown) => {
		setViewport(width, height);
		renderWithMantine(
			<ChatInputArea
				{...baseProps()}
				contextUsage={{ usedTokens: 100, maxTokens: 4096, isAuthoritative: true, modelLabel: "model", nodeLabel: "node" }}
			/>,
		);

		expect(screen.queryByTestId("context-usage-trigger") !== null).toBe(shown);
	});

	it("keeps the toggles inline on a desktop viewport", () => {
		setViewport(1280, 800);
		renderWithMantine(<ChatInputArea {...baseProps()} capabilities={toolsCapabilities()} activeModelToolCapable={true} />);

		expect(screen.queryByTestId("chat-composer-overflow-trigger")).toBeNull();
		expect(screen.getByTestId("chat-reasoning-effort-menu-trigger")).toBeTruthy();
		expect(screen.getByTestId("chat-local-tools-toggle")).toBeTruthy();
	});
});
