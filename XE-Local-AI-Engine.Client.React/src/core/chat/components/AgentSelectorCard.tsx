import {
	Badge,
	Box,
	Divider,
	Group,
	Paper,
	Popover,
	ScrollArea,
	Stack,
	Text,
	TextInput,
	Tooltip,
	UnstyledButton,
} from "@mantine/core";
import { IconCheck, IconChevronDown, IconChevronRight, IconSearch, IconUsers } from "@tabler/icons-react";
import { type KeyboardEvent, useMemo, useState } from "react";
import { useTranslation } from "react-i18next";

import type { AgentOption } from "@/core/agents/models/AgentOption";
import classes from "@/core/chat/components/ChatComposerToolbar.module.css";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";

// Show a search box once the agent list exceeds this many items.
const AGENT_SEARCH_THRESHOLD = 5;

const OPTION_SELECTOR = '[role="menuitemradio"]';

// ArrowUp/ArrowDown move focus between the rows (the search box counts as "above the first row"); Tab/Enter/Space and
// Escape come from the trapped Popover and the native buttons.
function moveOptionFocus(event: KeyboardEvent<HTMLElement>): void {
	if (event.key !== "ArrowDown" && event.key !== "ArrowUp") {
		return;
	}

	const options = Array.from(event.currentTarget.querySelectorAll<HTMLElement>(OPTION_SELECTOR));
	if (options.length === 0) {
		return;
	}

	event.preventDefault();
	const current = options.indexOf(document.activeElement as HTMLElement);
	const next = event.key === "ArrowDown" ? (current + 1) % options.length : current <= 0 ? options.length - 1 : current - 1;
	options[next]?.focus();
}

interface AgentOptionItemProps {
	agent: AgentOption;
	selected: boolean;
	onSelect: (id: string) => void;
}

function AgentOptionItem({ agent, selected, onSelect }: AgentOptionItemProps) {
	const { t } = useTranslation();
	const isOrchestrator = agent.kind === "Orchestrator";
	const hasPinnedModel = agent.modelProfile !== null && agent.modelProfile !== undefined && agent.modelProfile.trim().length > 0;

	return (
		<UnstyledButton
			data-testid={`chat-agent-selector-option-${agent.id}`}
			role="menuitemradio"
			aria-checked={selected}
			// Escape closes this picker, not the modal around it (Mantine's Modal honors this attribute).
			data-mantine-stop-propagation="true"
			onClick={() => onSelect(agent.id)}
			style={{
				display: "block",
				width: "100%",
				padding: "6px 10px",
				borderRadius: "var(--mantine-radius-sm)",
				background: selected ? "var(--mantine-primary-color-light)" : undefined,
				cursor: "pointer",
			}}
		>
			<Group gap={6} wrap="nowrap" align="flex-start">
				<Stack gap={2} style={{ flex: 1, minWidth: 0 }}>
					<Group gap={6} wrap="nowrap">
						{/* Wraps rather than clamps: the menu keeps its own width, so a long name stays readable in full. */}
						<Text size="sm" fw={600} style={{ minWidth: 0, overflowWrap: "anywhere" }}>
							{agent.name}
						</Text>
						{isOrchestrator ? (
							<Badge size="xs" variant="light" color="orange" style={{ flexShrink: 0 }}>
								{t("pages.chat.agentSelector.orchestratorBadge", "Orchestrator")}
							</Badge>
						) : null}
					</Group>
					{agent.description.trim().length > 0 ? (
						<Text size="xs" c="dimmed" lineClamp={1}>
							{agent.description}
						</Text>
					) : null}
					{hasPinnedModel ? (
						<Text size="xs" c="dimmed" lineClamp={1}>
							{t("pages.chat.agentSelector.pinnedModelHint", "Uses model: {{model}}", {
								model: withoutRuntimeScheme(agent.modelProfile ?? ""),
							})}
						</Text>
					) : null}
				</Stack>
				<IconChevronRight
					size={12}
					color="var(--mantine-color-dimmed)"
					style={{ opacity: selected ? 1 : 0, flexShrink: 0, marginTop: 2 }}
				/>
			</Group>
		</UnstyledButton>
	);
}

interface AgentSelectorCardProps {
	// The filtered+sorted agent list derived in Chat.tsx (single derivation site). AgentSelectorCard is
	// purely presentational — it does NOT call useAgentDefinitions itself.
	agentOptions: readonly AgentOption[];
	// Whether agent mode is currently on. Combined with selectedAgentId this drives the active trigger state and
	// which row is checked. The control has no separate on/off toggle: picking an agent enables
	// mode (onSelectAgent(id)); picking the "Default Assistant" row disables it (onSelectAgent("")).
	agentModeEnabled: boolean;
	selectedAgentId: string;
	// The conversation is bound to an agent the server runs whenever no agent is picked, so the Default Assistant row
	// cannot take effect: it is shown disabled with the reason instead of snapping back after a click.
	defaultOptionDisabled?: boolean;
	disabled?: boolean;
	// "" => Off (Default Assistant, agent mode disabled). Any other id => enable mode + stamp that agent.
	onSelectAgent: (agentId: string) => void;
}

export function AgentSelectorCard({
	agentOptions,
	agentModeEnabled,
	selectedAgentId,
	defaultOptionDisabled = false,
	disabled = false,
	onSelectAgent,
}: AgentSelectorCardProps) {
	const { t } = useTranslation();
	const [pickerOpened, setPickerOpened] = useState(false);
	const [searchQuery, setSearchQuery] = useState("");

	// Stale/empty-selection reconcile: a live agent is "selected" only when mode is on AND the persisted id still
	// maps to an agent in the live list. Otherwise the control reads as Off (Default Assistant).
	const selectedAgent = agentModeEnabled ? agentOptions.find((agent) => agent.id === selectedAgentId) : undefined;
	const isOff = selectedAgent === undefined;

	const defaultAgentLabel = t("pages.chat.defaultAgentName", "Default Assistant");
	const triggerLabel = selectedAgent?.name ?? defaultAgentLabel;
	const currentLabel = t("pages.chat.agentSelector.triggerCurrent", "Agent: {{name}}", { name: triggerLabel });
	const hasOptions = agentOptions.length > 0;
	const isDisabled = disabled || !hasOptions;
	const showSearch = agentOptions.length > AGENT_SEARCH_THRESHOLD;

	const filtered = useMemo(() => {
		const query = searchQuery.trim().toLowerCase();
		if (!query) {
			return agentOptions;
		}

		return agentOptions.filter(
			(agent) => agent.name.toLowerCase().includes(query) || agent.description.toLowerCase().includes(query),
		);
	}, [agentOptions, searchQuery]);

	const closePicker = (): void => {
		setPickerOpened(false);
		setSearchQuery("");
	};

	const select = (agentId: string): void => {
		onSelectAgent(agentId);
		closePicker();
	};

	return (
		<Popover
			position="top-start"
			offset={4}
			withinPortal={true}
			// The portalled dropdown is outside a parent Modal's focus trap: trap focus inside it so keyboard users
			// can reach the rows, and hand focus back to the trigger when it closes.
			trapFocus={true}
			returnFocus={true}
			shadow="md"
			opened={pickerOpened}
			onChange={(opened) => {
				setPickerOpened(opened);
				if (!opened) {
					setSearchQuery("");
				}
			}}
			width={260}
		>
			<Popover.Target>
				{/* The Paper stays Popover.Target's DIRECT child (a Tooltip in between swallows the anchor ref), so the
				    tooltip wraps the button inside. It carries the current choice, which is all a folded trigger shows. */}
				<Paper
					radius="md"
					data-testid="chat-agent-selector-selected"
					data-active={isOff ? undefined : "true"}
					className={classes["select-trigger"]}
				>
					<Tooltip
						label={currentLabel}
						withinPortal={true}
						openDelay={350}
						multiline={true}
						maw={300}
						events={{ hover: true, focus: true, touch: false }}
					>
						<UnstyledButton
							type="button"
							data-testid="chat-agent-selector-trigger"
							disabled={isDisabled}
							onClick={() => {
								if (!isDisabled) {
									setPickerOpened((previous) => !previous);
								}
							}}
							aria-disabled={isDisabled}
							aria-expanded={pickerOpened}
							aria-haspopup="menu"
							aria-label={currentLabel}
							// Stretched to the paper's full height so the whole 36px control is the hit area, not just the label.
							style={{ width: "100%", alignSelf: "stretch", display: "flex", alignItems: "center" }}
						>
							<Group gap="xs" wrap="nowrap" align="center" className={classes["select-content"]}>
								<IconUsers
									size={16}
									color={isOff ? "var(--mantine-color-dimmed)" : "var(--mantine-primary-color-filled)"}
									style={{ flexShrink: 0 }}
								/>
								<Text size="xs" fw={600} truncate="end" className={classes["select-label"]}>
									{triggerLabel}
								</Text>
								<IconChevronDown size={12} color="var(--mantine-color-dimmed)" className={classes["select-chevron"]} />
							</Group>
						</UnstyledButton>
					</Tooltip>
				</Paper>
			</Popover.Target>
			<Popover.Dropdown p={6} onKeyDown={moveOptionFocus}>
				<Stack gap={2}>
					{showSearch ? (
						<Box px="xs" pt={4} pb={2}>
							<TextInput
								placeholder={t("pages.chat.agentSelector.search", "Search agents…")}
								aria-label={t("pages.chat.agentSelector.search", "Search agents…")}
								size="xs"
								leftSection={<IconSearch size={14} />}
								value={searchQuery}
								onChange={(event) => setSearchQuery(event.currentTarget.value)}
								data-mantine-stop-propagation="true"
								data-testid="chat-agent-selector-search"
							/>
						</Box>
					) : null}
					{/* Off / Default Assistant row — picking it disables agent mode (onSelectAgent("")). Always shown so the
					    user can return to the node default in one click without a separate toggle. */}
					<Stack gap={2} role="menu" aria-label={t("pages.chat.agentSelector.triggerLabel", "Agent")}>
						<UnstyledButton
							data-testid="chat-agent-selector-option-off"
							role="menuitemradio"
							aria-checked={isOff}
							aria-disabled={defaultOptionDisabled}
							disabled={defaultOptionDisabled}
							data-mantine-stop-propagation="true"
							onClick={() => select("")}
							style={{
								display: "block",
								width: "100%",
								padding: "6px 10px",
								borderRadius: "var(--mantine-radius-sm)",
								background: isOff ? "var(--mantine-primary-color-light)" : undefined,
								cursor: defaultOptionDisabled ? "not-allowed" : "pointer",
								opacity: defaultOptionDisabled ? 0.6 : undefined,
							}}
						>
							<Group gap={6} wrap="nowrap" align="flex-start">
								<Stack gap={2} style={{ flex: 1, minWidth: 0 }}>
									<Text size="sm" fw={600} lineClamp={1}>
										{t("pages.chat.defaultAgentName", "Default Assistant")}
									</Text>
									<Text size="xs" c="dimmed" lineClamp={1}>
										{defaultOptionDisabled
											? t(
													"pages.chat.agentSelector.offOptionBoundHint",
													"This conversation is bound to its agent; pick another agent instead",
												)
											: t("pages.chat.agentSelector.offOptionHint", "No agent — uses the node default")}
									</Text>
								</Stack>
								<IconCheck
									size={12}
									color="var(--mantine-primary-color-filled)"
									style={{ opacity: isOff ? 1 : 0, flexShrink: 0, marginTop: 2 }}
								/>
							</Group>
						</UnstyledButton>
						<Divider my={4} />
						<ScrollArea.Autosize mah={320} type="auto" offsetScrollbars={true}>
							<Stack gap={2}>
								{filtered.map((agent) => (
									<AgentOptionItem
										key={agent.id}
										agent={agent}
										selected={agent.id === selectedAgentId && !isOff}
										onSelect={select}
									/>
								))}
							</Stack>
						</ScrollArea.Autosize>
					</Stack>
					{filtered.length === 0 ? (
						<Text size="sm" c="dimmed" px="sm" py="xs" ta="center">
							{t("pages.chat.agentSelector.noResults", "No agents found")}
						</Text>
					) : null}
					<Divider my={4} />
					<Text size="xs" c="dimmed" px="sm" py={4} lh={1.4}>
						{t("pages.chat.agentSelector.hint", "Choose an agent defined on this node.")}
					</Text>
				</Stack>
			</Popover.Dropdown>
		</Popover>
	);
}
