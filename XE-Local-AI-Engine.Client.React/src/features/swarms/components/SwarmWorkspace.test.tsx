// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import { ApiError } from "@/core/api/errors/ApiError";
import {
	getSwarmArtifactQueryKey,
	listAgentDefinitionsQueryKey,
	listLocalModelsQueryKey,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { ConfirmContext } from "@/core/ui/context/ConfirmContext";
import { SwarmActions } from "@/features/swarms/components/SwarmActions";
import { SwarmBoard } from "@/features/swarms/components/SwarmBoard";
import { SwarmConnections } from "@/features/swarms/components/SwarmConnections";
import { SwarmEvents } from "@/features/swarms/components/SwarmEvents";
import { SwarmExchange } from "@/features/swarms/components/SwarmExchange";
import { SwarmFacts } from "@/features/swarms/components/SwarmFacts";
import { SwarmFiles } from "@/features/swarms/components/SwarmFiles";
import { SwarmKnowledge } from "@/features/swarms/components/SwarmKnowledge";
import { SwarmMailbox } from "@/features/swarms/components/SwarmMailbox";
import { SwarmMembers } from "@/features/swarms/components/SwarmMembers";
import { SwarmMemory } from "@/features/swarms/components/SwarmMemory";
import { SwarmResources } from "@/features/swarms/components/SwarmResources";
import { RoundHistory, SwarmRounds } from "@/features/swarms/components/SwarmRounds";
import { SwarmSources } from "@/features/swarms/components/SwarmSources";
import { SwarmWorkspace } from "@/features/swarms/components/SwarmWorkspace";
import { nextCommand, type SwarmState } from "@/features/swarms/models/SwarmModels";
import { useUploadSwarmSource } from "@/features/swarms/queries/useSwarms";
import { chooseOption, openOptions } from "@/test/ChooseOption";
import { createProvidersWrapper, createTestQueryClient, renderWithProviders } from "@/test/RenderWithProviders";

const api = vi.hoisted(() => ({
	getSwarmFact: vi.fn(),
	getSwarmMemory: vi.fn(),
	getSwarmPart: vi.fn(),
	getSwarmRound: vi.fn(),
	upload: vi.fn<(input: { path: { operationId: string; expectedVersion: number } }) => Promise<unknown>>(),
	listSwarmEvents: vi.fn(({ query }: { query: { after: number } }) =>
		Promise.resolve({
			data: {
				events: Array.from({ length: 64 }, (_, index) => ({
					sequence: query.after + index + 1,
					kind: "Started",
					occurredAtUtc: 10,
				})),
			},
		}),
	),
}));
vi.mock("@/core/api/generated", async (load) => ({ ...(await load<typeof import("@/core/api/generated")>()), ...api }));

vi.mock("@/core/api/generated/@tanstack/react-query.gen", async (load) => ({
	...(await load<typeof import("@/core/api/generated/@tanstack/react-query.gen")>()),
	uploadSwarmSourceMutation: () => ({ mutationFn: api.upload }),
}));

const live = vi.hoisted(() => ({ hub: vi.fn(), workspace: vi.fn() }));
vi.mock("@/features/swarms/hooks/useSwarmHub", () => ({ useSwarmHub: live.hub }));
vi.mock("@/features/swarms/queries/useSwarms", async (load) => ({
	...(await load<typeof import("@/features/swarms/queries/useSwarms")>()),
	useSwarm: live.workspace,
}));

const readings = vi.hoisted(() => ({ resources: vi.fn(), models: vi.fn() }));
vi.mock("@/core/runtime/useRuntimeResources", () => ({ useRuntimeResources: readings.resources }));
vi.mock("@/core/loaded-models/queries/useRunningModels", () => ({ useRunningModels: readings.models }));

vi.mock("@/core/api/useWorkSessionFiles", () => ({
	useWorkSessionCapability: () => ({ data: { enabled: true } }),
	useWorkSessionList: () => ({ data: { items: [{ id: "session", title: "Work" }] } }),
	useWorkSession: (id: string) => ({ data: id ? { id, title: "Work", version: 7, status: "Paused" } : undefined }),
	useWorkSessionArtifacts: () => ({
		data: { items: [{ id: "source", name: "Guide", contentSha256: "sum", sizeBytes: 17, isValid: true }] },
	}),
}));

const state: SwarmState = {
	title: "Team",
	model: "model",
	assignment: "A guide",
	status: "Running",
	participants: ["Author", "Reviewer"].map((label) => ({
		id: label,
		definitionId: "shared",
		definitionVersion: 1,
		artifactId: label,
		label,
		objective: "Write",
		reasoningEffort: null,
	})),
	grants: [{ senderId: "Reviewer", recipientId: "Author", enabled: true }],
	tasks: [
		{
			id: "draft",
			participantId: "Author",
			instruction: "Write",
			inputTaskIds: [],
			status: "Completed",
			result: { id: "revision", number: 1, parentId: null, sequence: 5, sizeBytes: 20 },
		},
	],
};
const sharedSource = {
	id: "doc",
	generation: "pin",
	name: "Guide",
	origin: "Paste",
	digest: "hash",
	partial: false,
	length: 17,
	bytes: 17,
	parts: 1,
	addedAtUtc: 1,
	mode: "Full",
	audience: ["Author", "Reviewer"],
};
const fact = {
	id: "confirmed",
	generation: "grant",
	kind: "Environment",
	key: "gold",
	version: "1",
	type: "Text",
	digest: "digest",
	length: 2,
	updatedAtUtc: 20,
	ownerId: "owner",
	audience: [],
};
afterEach(cleanup);

function workspaceAt(
	snapshot: SwarmState,
	version: number,
	notification = version,
	factIdsByParticipant?: Record<string, string[]>,
) {
	readings.models.mockReturnValue({ isError: true });
	readings.resources.mockReturnValue({ isError: true });
	live.hub.mockReturnValue({ connected: true, frames: {}, version: notification });
	live.workspace.mockReturnValue({ data: { workspaceId: "team", version, state: snapshot, factIdsByParticipant } });
	return (
		<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
			<SwarmWorkspace workspaceId="team" />
		</ConfirmContext.Provider>
	);
}

describe("Swarm Studio", () => {
	it("confirms exact number text and a private initial audience without applying an agent response", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmFacts
					stale={false}
					state={state}
					workspaceId="workspace"
					version={3}
					disabled={false}
					restricted={[]}
					send={send}
				/>
			</ConfirmContext.Provider>,
		);
		fireEvent.change(screen.getByRole("textbox", { name: "Key" }), { target: { value: "party.gold" } });
		fireEvent.change(screen.getByRole("textbox", { name: "Exact value" }), { target: { value: "9007199254740993" } });
		const save = screen.getByRole("button", { name: "Confirm value" });
		fireEvent.click(save);
		await waitFor(() =>
			expect(confirm).toHaveBeenCalledWith(
				expect.objectContaining({ description: expect.stringContaining("Environment.party.gold") }),
			),
		);
		expect(send).not.toHaveBeenCalled();
		fireEvent.click(save);
		await waitFor(() =>
			expect(send).toHaveBeenCalledWith(
				{
					action: "ConfirmFact",
					fact: {
						kind: "Environment",
						key: "party.gold",
						type: "Text",
						value: "9007199254740993",
						expectedVersion: "0",
						audience: [],
					},
				},
				expect.any(Function),
			),
		);
	});

	it("permits withdrawal after cancellation while blocking new values and restoration", async () => {
		const current = { ...fact, version: "2" };
		const session = { round: "1", plan: { roles: [] }, facts: [current] };
		const snapshot = { ...state, status: "Cancelled", session };
		api.getSwarmFact
			.mockResolvedValueOnce({ data: { fact: current, value: "Current value" } })
			.mockResolvedValueOnce({ data: { fact, value: "Older value" } });
		const { wrapper } = createProvidersWrapper();
		const view = render(workspaceAt(snapshot, 3), { wrapper });
		fireEvent.click(screen.getByRole("tab", { name: "Confirmed state" }));
		await screen.findByText("Current value");
		expect(screen.getByLabelText("Exact value")).toHaveProperty("disabled", true);
		expect(screen.getByRole("button", { name: "Confirm value" })).toHaveProperty("disabled", true);
		fireEvent.click(screen.getByRole("button", { name: "Older" }));
		await screen.findByText("Older value");
		expect(screen.getByRole("button", { name: "Restore as a new version" })).toHaveProperty("disabled", true);
		expect(screen.getByRole("button", { name: "Withdraw value" })).toHaveProperty("disabled", false);
		view.rerender(workspaceAt(snapshot, 3, 4));
		expect(screen.queryByRole("button", { name: "Withdraw value" })).toBeNull();
	});

	it("preserves corrections and history navigation while refreshing protected data", async () => {
		const session = { round: "4", tasks: "4", attempts: "4", plan: { roles: [] }, facts: [fact] };
		api.getSwarmFact.mockResolvedValue({ data: { fact, value: "private original" } });
		api.getSwarmRound.mockResolvedValue({ data: { tasks: [{ ...state.tasks[0], instruction: "Past review" }] } });
		const workspace = (version: number, notification: number) => workspaceAt({ ...state, session }, version, notification);
		const { wrapper } = createProvidersWrapper();
		const view = render(workspace(5, 5), { wrapper });
		fireEvent.click(screen.getByRole("tab", { name: "Confirmed state" }));
		await screen.findByText("private original");
		const field = screen.getByRole("textbox", { name: "Exact value" });
		field.focus();
		fireEvent.change(field, { target: { value: "next value" } });
		view.rerender(workspace(5, 6));
		expect(screen.queryByText("private original")).toBeNull();
		expect(field).toHaveProperty("disabled", false);
		expect(screen.queryByRole("button", { name: "Withdraw value" })).toBeNull();
		expect(screen.getByRole("button", { name: "Confirm value" }).hasAttribute("disabled")).toBe(true);
		view.rerender(workspace(6, 6));
		await screen.findByText("private original");
		expect(screen.getByDisplayValue("next value")).toBe(field);
		expect(document.activeElement).toBe(field);
		fireEvent.click(screen.getByRole("tab", { name: "Past rounds" }));
		fireEvent.click(screen.getByRole("button", { name: "Previous round" }));
		await screen.findByText("Past review");
		view.rerender(workspace(6, 7));
		expect(screen.queryByText("Past review")).toBeNull();
		view.rerender(workspace(7, 7));
		await screen.findByText("Past review");
		expect(screen.getByText("Round 2")).toBeDefined();
	});

	it("withdraws cached reads when a knowledge pin expires without a workspace version change", async () => {
		const memory = {
			sequence: 1,
			through: 1,
			offset: 0,
			length: 10,
			digest: "digest",
			sourceId: "summary",
			access: { sources: ["pin"] },
			model: "model",
			inputTokens: 10,
			outputTokens: 4,
			timing: null,
			finishReason: "stop",
		};
		const source = {
			id: "doc",
			name: "Guide",
			origin: "Knowledge",
			digest: "digest",
			generation: "pin",
			length: 10,
			bytes: 10,
			parts: 1,
			partial: false,
			addedAtUtc: 20,
		};
		api.getSwarmFact.mockResolvedValueOnce({ data: { fact, value: "private fact" } });
		api.getSwarmMemory.mockResolvedValueOnce({ data: { cursor: memory, text: "private summary", start: 0, end: 10, total: 10 } });
		api.getSwarmRound.mockResolvedValueOnce({ data: { tasks: [{ ...state.tasks[0], instruction: "private turn" }] } });
		const panels = (stale: boolean) => {
			const session = {
				round: "2",
				tasks: "2",
				attempts: "2",
				plan: { roles: [] },
				facts: [fact],
				sources: [{ ...source, stale }],
			};
			const participants = state.participants.map((member) => ({ ...member, memory }));
			const props = { state: { ...state, session, participants }, workspaceId: "team", version: 5, send: vi.fn() };
			return (
				<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
					<SwarmFacts {...props} stale={false} restricted={[]} disabled={false} />
					<SwarmMemory {...props} disabled={false} />
					<RoundHistory {...props} stale={false} busy={false} />
				</ConfirmContext.Provider>
			);
		};
		const { wrapper } = createProvidersWrapper();
		const view = render(panels(false), { wrapper });
		const protectedText = ["private fact", "private summary", "private turn"];
		await Promise.all(protectedText.map((text) => screen.findByText(text)));
		for (const read of [api.getSwarmFact, api.getSwarmMemory, api.getSwarmRound]) {
			read.mockClear().mockRejectedValueOnce(new Error("Restricted"));
		}
		view.rerender(panels(true));
		for (const text of protectedText) {
			expect(screen.queryByText(text)).toBeNull();
		}
		await waitFor(() => {
			expect(api.getSwarmFact).toHaveBeenCalledOnce();
			expect(api.getSwarmMemory).toHaveBeenCalledOnce();
			expect(api.getSwarmRound).toHaveBeenCalledOnce();
		});
	});

	it.each(["retired", "archived"])(
		"limits document and fact updates to active recipients after a reader is %s",
		async (phase) => {
			const send = vi.fn();
			const confirm = vi.fn().mockResolvedValue(true);
			const current = { ...fact, version: "2", audience: sharedSource.audience };
			api.getSwarmPart.mockResolvedValue({ data: { start: 0, text: "Guide text" } });
			api.getSwarmFact.mockResolvedValue({ data: { fact: current, value: "Current value" } });
			function Editors({
				version,
				stale = false,
				generation = sharedSource.generation,
			}: {
				version: number;
				stale?: boolean;
				generation?: string;
			}) {
				const upload = useUploadSwarmSource("team");
				const session = { round: "2", plan: { roles: [] }, sources: [{ ...sharedSource, generation }], facts: [current] };
				const participants =
					version === 1
						? state.participants
						: state.participants
								.filter((member) => phase === "retired" || member.id === "Author")
								.map((member) => ({ ...member, retired: member.id === "Reviewer" }));
				const props = {
					state: { ...state, status: "Paused", participants, session },
					workspaceId: "team",
					version,
					disabled: stale,
					stale,
					send,
				};
				return (
					<ConfirmContext.Provider value={{ confirm }}>
						<SwarmSources {...props} upload={upload} busy={stale} />
						<SwarmFacts {...props} restricted={[]} />
					</ConfirmContext.Provider>
				);
			}
			const { wrapper } = createProvidersWrapper();
			const initial = phase === "retired" ? 1 : 2;
			const view = render(<Editors version={initial} />, { wrapper });
			await screen.findByText("Guide text");
			await chooseOption("Reading mode", "Analysis in batches");
			fireEvent.change(screen.getByLabelText("Exact value"), { target: { value: "Correction" } });
			view.rerender(<Editors version={initial} stale={true} />);
			expect(screen.queryByText("Guide text")).toBeNull();
			expect(screen.queryByLabelText("Inspect source")).toBeNull();
			expect(screen.queryByRole("button", { name: "Save access" })).toBeNull();
			view.rerender(<Editors version={2} />);
			await screen.findByText("Guide text");
			expect(screen.getByRole("combobox", { name: "Reading mode" })).toHaveProperty("value", "Analysis in batches");
			await screen.findByText("Current value");
			fireEvent.click(screen.getByRole("button", { name: "Save access" }));
			await waitFor(() =>
				expect(send).toHaveBeenCalledWith({
					action: "ShareSource",
					source: expect.objectContaining({ mode: "Coverage", audience: ["Author"] }),
				}),
			);
			fireEvent.click(screen.getByRole("button", { name: "Confirm value" }));
			await waitFor(() =>
				expect(send).toHaveBeenCalledWith(
					{ action: "ConfirmFact", fact: expect.objectContaining({ value: "Correction", audience: ["Author"] }) },
					expect.any(Function),
				),
			);
			api.getSwarmFact.mockResolvedValueOnce({ data: { fact: { ...current, version: "1" }, value: "Earlier value" } });
			fireEvent.click(screen.getByRole("button", { name: "Older" }));
			await screen.findByText("Earlier value");
			expect(screen.getByText(/Author, Reviewer/)).toBeTruthy();
			fireEvent.click(screen.getByRole("button", { name: "Restore as a new version" }));
			await waitFor(() =>
				expect(send).toHaveBeenCalledWith(
					{ action: "ConfirmFact", fact: expect.objectContaining({ restoreVersion: "1", audience: ["Author"] }) },
					expect.any(Function),
				),
			);
			for (const [dialog] of confirm.mock.calls) {
				expect(dialog.description).toContain("Author");
				expect(dialog.description).not.toContain("Reviewer");
			}
			view.rerender(<Editors version={3} generation="new-access" />);
			await screen.findByText("Guide text");
			expect(screen.getByRole("combobox", { name: "Reading mode" })).toHaveProperty("value", "Full text");
		},
	);

	it("keeps a focused draft on a concurrent correction and binds review to the new version and readers", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValue(true);
		const fact = {
			id: "ledger",
			generation: "grant",
			kind: "Environment",
			key: "place",
			type: "Text",
			digest: "digest",
			length: 5,
			updatedAtUtc: 20,
			ownerId: "owner",
		};
		const editor = (version: string, value: string, audience: string[]) => {
			const updated = { ...fact, version, audience };
			api.getSwarmFact.mockResolvedValue({ data: { fact: updated, value } });
			const session = { round: "2", tasks: "2", attempts: "3", plan: { roles: [] }, facts: [updated] };
			return (
				<ConfirmContext.Provider value={{ confirm }}>
					<SwarmFacts
						workspaceId="review"
						send={send}
						stale={false}
						restricted={[]}
						version={Number(version)}
						state={{ ...state, session }}
						disabled={false}
					/>
				</ConfirmContext.Provider>
			);
		};
		const { wrapper } = createProvidersWrapper();
		const view = render(editor("1", "Birch", ["Author"]), { wrapper });
		await screen.findByText("Birch");
		const input = screen.getByRole("textbox", { name: "Exact value" });
		input.focus();
		fireEvent.change(input, { target: { value: "Cedar" } });
		view.rerender(editor("2", "Maple", []));
		await screen.findByText("Maple");
		expect(document.activeElement).toBe(input);
		expect(screen.getByDisplayValue("Cedar")).toBe(input);
		const save = screen.getByRole("button", { name: "Confirm value" });
		expect(save).toHaveProperty("disabled", true);
		fireEvent.change(input, { target: { value: "Elm" } });
		expect(save).toHaveProperty("disabled", true);
		fireEvent.click(screen.getByRole("button", { name: "Keep my draft after reviewing version 2" }));
		expect(send).not.toHaveBeenCalled();
		fireEvent.click(save);
		await waitFor(() =>
			expect(send).toHaveBeenCalledWith(
				{ action: "ConfirmFact", fact: expect.objectContaining({ value: "Elm", expectedVersion: "2", audience: [] }) },
				expect.any(Function),
			),
		);
	});

	it("reflects independent slot previews, device-wide usage and unavailable readings", () => {
		const detail = { workspaceId: "team", version: 3, state, totalSwarmSlots: 2, activeSwarmSlots: 1 };
		readings.models.mockReturnValue({ data: [{ modelName: "Example", isBusy: true }] });
		readings.resources.mockReturnValue({
			data: {
				ram: { usedBytes: 123, totalBytes: 456 },
				gpus: [{ index: 0, utilizationPercent: 63, usedBytes: 456, totalBytes: 789 }],
			},
		});
		renderWithProviders(<SwarmResources detail={detail} activePreviews={2} />);
		expect(screen.getByText(/2 of 2 active · 0 free/)).toBeDefined();
		expect(screen.getByText(/GPU 0 · 63%/)).toBeDefined();
		expect(screen.getByText(/Example \(active\)/)).toBeDefined();
		cleanup();
		readings.models.mockReturnValue({ isError: true });
		readings.resources.mockReturnValue({ isError: true });
		renderWithProviders(<SwarmResources detail={{ ...detail, totalSwarmSlots: 0, activeSwarmSlots: 0 }} activePreviews={0} />);
		expect(screen.getByText(/Single turn/)).toBeDefined();
		expect(screen.getByText(/GPU activity and memory unavailable/)).toBeDefined();
		expect(screen.getByText(/Resident models · Unavailable/)).toBeDefined();
	});
	it("replays the original command after a lost response and gives changed instructions a fresh id", () => {
		const note = { action: "Steer", text: "Check units", participantId: "Reviewer", inputTaskIds: [] };
		const first = nextCommand(note, 3);
		expect(nextCommand({ ...note }, 5, first)).toEqual(first);
		const changed = nextCommand({ ...note, text: "Check dates" }, 5, first);
		expect(changed.operationId).not.toBe(first.operationId);
		expect(changed.expectedVersion).toBe(5);
		expect(nextCommand(note, 5).operationId).not.toBe(first.operationId);
	});

	it("shows the selected revision as text and returns focus to its button on Escape", async () => {
		const client = createTestQueryClient();
		client.setDefaultOptions({ queries: { staleTime: Number.POSITIVE_INFINITY, retry: false } });
		const path = { workspaceId: "team", revisionId: "revision" };
		const content = "<b>artifact</b>";
		client.setQueryData(getSwarmArtifactQueryKey({ path }), {
			revisionId: "revision",
			content,
			mediaType: "text/plain",
			contentHash: "digest",
		});
		renderWithProviders(<SwarmBoard workspaceId="team" state={state} />, { queryClient: client });
		const trigger = screen.getByRole("button", { name: "Read version 1 · Author" });
		trigger.focus();
		fireEvent.click(trigger);
		expect((await screen.findByText(content)).querySelector("b")).toBeNull();
		expect(screen.getByText("SHA-256 digest")).toBeDefined();
		const close = screen.getByRole("button", { name: "Close" });
		close.focus();
		fireEvent.keyDown(close, { key: "Escape" });
		await waitFor(() => expect(document.activeElement).toBe(trigger));
	});

	it("binds a retained copy to the displayed session, audience and digest after confirmation", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmFiles detail={{ state, workspaceId: "team", version: 5, canRelease: false }} busy={false} send={send} />
			</ConfirmContext.Provider>,
		);
		fireEvent.click(screen.getByRole("combobox", { name: "Work Session" }));
		fireEvent.click(await screen.findByRole("option", { name: /Work · session/ }));
		fireEvent.click(screen.getByRole("combobox", { name: "File to copy" }));
		fireEvent.click(await screen.findByRole("option", { name: /Guide ·/ }));
		const button = screen.getByRole("button", { name: "Copy to workspace" });
		fireEvent.click(button);
		await waitFor(() =>
			expect(confirm).toHaveBeenCalledWith(expect.objectContaining({ description: expect.stringContaining("SHA-256 sum") })),
		);
		expect(send).not.toHaveBeenCalled();
		fireEvent.click(button);
		await waitFor(() =>
			expect(send).toHaveBeenCalledWith(
				{
					action: "Import",
					copy: { audience: "PrivateWorkspace", sourceId: "source", contentHash: "sum", sessionId: "session", sessionVersion: 7 },
				},
				expect.any(Function),
			),
		);
		expect(screen.queryByRole("button", { name: "Release to session" })).toBeNull();
	});

	it("allows confirmed deletion after access is withdrawn without reading or releasing the revision", async () => {
		const client = createTestQueryClient();
		client.setDefaultOptions({ queries: { staleTime: Number.POSITIVE_INFINITY, retry: false } });
		const queryKey = getSwarmArtifactQueryKey({ path: { workspaceId: "team", revisionId: "revision" } });
		client.setQueryData(queryKey, {
			revisionId: "revision",
			mediaType: "text/plain",
			content: "private draft",
			contentHash: "digest",
		});
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		const detail = { state, workspaceId: "team", version: 6, canRelease: true, restrictedRevisions: ["revision"] };
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmFiles detail={detail} busy={false} send={send} />
			</ConfirmContext.Provider>,
			{ queryClient: client },
		);
		fireEvent.click(screen.getByRole("combobox", { name: "Revision" }));
		fireEvent.click(await screen.findByRole("option", { name: /Author.*Access withdrawn/ }));
		expect(client.getQueryCache().find({ queryKey })?.getObserversCount()).toBe(0);
		expect(screen.queryByText("private draft")).toBeNull();
		expect(screen.queryByRole("button", { name: "Share this revision" })).toBeNull();
		fireEvent.click(screen.getByRole("combobox", { name: "Work Session" }));
		fireEvent.click(await screen.findByRole("option", { name: /Work · session/ }));
		fireEvent.change(screen.getByLabelText("New file name"), { target: { value: "Copy" } });
		expect(screen.getByRole("button", { name: "Release to session" })).toHaveProperty("disabled", true);
		const remove = screen.getByRole("button", { name: "Delete revision" });
		fireEvent.click(remove);
		await waitFor(() => expect(confirm).toHaveBeenCalledOnce());
		expect(send).not.toHaveBeenCalled();
		fireEvent.click(remove);
		await waitFor(() =>
			expect(send).toHaveBeenCalledWith({ action: "DeleteRevision", revisionId: "revision" }, expect.any(Function)),
		);
	});

	it("withdraws an open revision when its access changes", async () => {
		const client = createTestQueryClient();
		client.setDefaultOptions({ queries: { staleTime: Number.POSITIVE_INFINITY, retry: false } });
		client.setQueryData(getSwarmArtifactQueryKey({ path: { workspaceId: "team", revisionId: "revision" } }), {
			revisionId: "revision",
			mediaType: "text/plain",
			content: "restricted body",
			contentHash: "digest",
		});
		const { wrapper } = createProvidersWrapper({ queryClient: client });
		const view = render(<SwarmBoard workspaceId="team" state={state} />, { wrapper });
		fireEvent.click(screen.getByRole("button", { name: "Read version 1 · Author" }));
		expect(await screen.findByText("restricted body")).toBeDefined();
		view.rerender(<SwarmBoard workspaceId="team" state={state} restricted={["revision"]} />);
		await waitFor(() => expect(screen.queryByText("restricted body")).toBeNull());
		expect(screen.getByText("Access withdrawn")).toBeDefined();
	});

	it("shows an earlier delivery and can withdraw its share even after the answer leaves recent history", () => {
		const send = vi.fn();
		const recent = state.tasks.map((task) => ({ ...task, participantId: "Reviewer" }));
		const session = { round: "2", tasks: "2", attempts: "1", plan: { roles: [] }, recent };
		const delivered = {
			...state,
			session,
			tasks: [],
			deliveries: [
				{
					id: "earlier",
					senderId: "Reviewer",
					recipientId: "Author",
					sequence: 6,
					sourceTaskId: "draft",
					revisionId: "revision",
					subscriptionId: "share",
				},
			],
			subscriptions: [
				{ id: "share", topic: "Revision", recipientId: "Author", enabled: true, revisionId: "revision" },
				{ id: "closed", topic: "Revision", recipientId: "Author", enabled: false, revisionId: "removed" },
			],
		};
		const detail = { state: delivered, workspaceId: "team", version: 8 };
		const { wrapper } = createProvidersWrapper();
		const view = render(
			<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
				<SwarmMailbox state={delivered} active={true} busy={false} send={send} />
				<SwarmConnections detail={detail} />
			</ConfirmContext.Provider>,
			{ wrapper },
		);
		expect(screen.getByText("Version 1 · Revision revision")).toBeTruthy();
		expect(screen.getByText("Reviewer to Author · 1")).toBeTruthy();
		const later = { ...delivered, deliveries: [], session: { ...session, recent: [] } };
		view.rerender(
			<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
				<SwarmFiles detail={{ ...detail, state: later }} busy={false} send={send} />
			</ConfirmContext.Provider>,
		);
		expect(screen.queryByText(/removed/)).toBeNull();
		fireEvent.click(screen.getByRole("button", { name: "Withdraw Author’s access to revision revision" }));
		expect(send).toHaveBeenCalledWith({ action: "Unsubscribe", participantId: "Author", revisionId: "revision" });
	});

	it("shows only permitted deliveries and allows keyboard inspection from the equivalent list", () => {
		const deliveries = [
			{ id: "shared", senderId: "Reviewer", recipientId: "Author", sequence: 1, revisionId: "revision" },
			{ id: "hidden", senderId: "Author", recipientId: "Reviewer", sequence: 2 },
			{ id: "off", senderId: "Reviewer", recipientId: "Author", sequence: 3, revoked: true },
		];
		const detail = { state: { ...state, deliveries }, workspaceId: "team", version: 3 };
		const { wrapper } = createProvidersWrapper();
		const view = render(<SwarmConnections detail={detail} />, { wrapper });
		expect(screen.getByText("Reviewer to Author · 1")).toBeDefined();
		expect(screen.queryByText(/Author to Reviewer/)).toBeNull();
		const reviewer = screen.getByRole("button", { name: "2. Reviewer" });
		fireEvent.click(reviewer);
		expect(reviewer.getAttribute("aria-pressed")).toBe("true");
		expect(screen.getByText(/Definition v1/)).toBeDefined();
		view.rerender(<SwarmConnections detail={{ ...detail, restrictedRevisions: ["revision"] }} />);
		expect(screen.getByText("No shared deliveries to show.")).toBeDefined();
	});

	it("requires the author to accept a newer state version before sending a shared update", async () => {
		const send = vi.fn();
		const props = { state, recipient: "Author", send, busy: false };
		const { wrapper } = createProvidersWrapper();
		const view = render(<SwarmExchange {...props} />, { wrapper });
		await chooseOption("Message type", "Environment");
		fireEvent.change(screen.getByRole("textbox", { name: "State key" }), { target: { value: "tick" } });
		fireEvent.change(screen.getByRole("textbox", { name: "Message content" }), { target: { value: "  next  " } });
		const post = {
			key: "tick",
			version: 1,
			kind: "Environment",
			id: "v1",
			sequence: 2,
			schemaVersion: 1,
			createdAtUtc: 2,
			expiresAtUtc: 10,
			hops: 0,
		};
		view.rerender(<SwarmExchange {...props} state={{ ...state, posts: [post] }} />);
		const button = screen.getByRole("button", { name: "Send message" });
		fireEvent.click(button);
		expect(send).not.toHaveBeenCalled();
		fireEvent.click(screen.getByRole("button", { name: "Use current version 1" }));
		fireEvent.click(button);
		expect(send).toHaveBeenCalledWith(
			{ action: "Send", text: "next", route: { kind: "Environment", key: "tick", recipients: ["Author"], expectedVersion: 1 } },
			expect.any(Function),
		);
	});

	it("binds a subscription to the permitted sender and the selected recipient", () => {
		const send = vi.fn();
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
				<SwarmMailbox state={state} active={true} busy={false} send={send} />
			</ConfirmContext.Provider>,
		);
		fireEvent.click(screen.getByRole("button", { name: "Subscribe" }));
		expect(send).toHaveBeenCalledWith({ action: "Subscribe", senderId: "Reviewer", participantId: "Author" });
	});

	it("requires confirmation against the displayed endpoint and exact request, then blocks an ambiguous retry", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		const target = "ext:review/assistant";
		const effect = {
			request: { kind: "Inference", target, taskId: "review" },
			participantId: "Reviewer",
			destination: "https://example.test/v1/",
			audience: "Cloud",
			id: "request",
			lineage: ["source"],
			createdAtUtc: 1,
			expiresAtUtc: 600,
			digest: "request-digest",
			status: "Proposed",
		};
		const task = {
			id: "review",
			participantId: "Reviewer",
			effectId: "request",
			status: "Approval",
			instruction: "Review only",
			inputTaskIds: [],
		};
		const detail = {
			workspaceId: "team",
			version: 3,
			state: { ...state, status: "Paused", tasks: [task], effects: [effect] },
			providerTargets: [target],
		};
		const card = (status: string) => (
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmActions
					detail={{ ...detail, state: { ...detail.state, effects: [{ ...effect, status }] } }}
					busy={false}
					active={false}
					send={send}
				/>
			</ConfirmContext.Provider>
		);
		const { wrapper } = createProvidersWrapper();
		const view = render(card("Proposed"), { wrapper });
		expect(screen.getByText("Review only")).toBeDefined();
		const approve = screen.getByRole("button", { name: "Approve once" });
		fireEvent.click(approve);
		await waitFor(() => expect(confirm).toHaveBeenCalledOnce());
		expect(confirm.mock.calls[0]?.[0].description).toContain(effect.destination);
		expect(confirm.mock.calls[0]?.[0].description).toContain(effect.digest);
		expect(send).not.toHaveBeenCalled();
		fireEvent.click(approve);
		await waitFor(() =>
			expect(send).toHaveBeenCalledWith({ action: "ApproveAction", decision: { effectId: "request", digest: "request-digest" } }),
		);
		view.rerender(card("Indeterminate"));
		expect(screen.queryByRole("button", { name: "Approve once" })).toBeNull();
		expect(screen.queryByRole("button", { name: "Return to local model" })).toBeNull();
		expect(screen.getByRole("button", { name: "Record as reviewed" })).toBeDefined();
	});

	it("keeps a private tool decision bound to the exact participant, arguments and available inputs", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValue(true);
		const args = JSON.stringify({ expression: "6*7" });
		const effect = {
			request: { kind: "Tool", target: "Calculate", taskId: "calculate", argumentsJson: args },
			participantId: "Reviewer",
			destination: "Local",
			audience: "Private",
			id: "action",
			lineage: [],
			createdAtUtc: 1,
			expiresAtUtc: 600,
			digest: "tool-digest",
			status: "Proposed",
		};
		const card = (participantId: string, restricted = false) => {
			const task = {
				id: "calculate",
				participantId: "Reviewer",
				effectId: "action",
				status: "Approval",
				instruction: "Sum",
				inputTaskIds: restricted ? ["draft"] : [],
			};
			const detail = {
				workspaceId: "team",
				version: 3,
				restrictedRevisions: ["revision"],
				toolOffers: [{ name: "Calculate", parameterSchema: "{}", participantId }],
				state: { ...state, status: "Paused", tasks: [...state.tasks, task], effects: [effect] },
			};
			return (
				<ConfirmContext.Provider value={{ confirm }}>
					<SwarmActions detail={detail} busy={false} active={false} send={send} />
				</ConfirmContext.Provider>
			);
		};
		const { wrapper } = createProvidersWrapper();
		const view = render(card("Author"), { wrapper });
		const approve = screen.getByRole("button", { name: "Approve once" });
		expect(approve).toHaveProperty("disabled", true);
		view.rerender(card("Reviewer", true));
		expect(approve).toHaveProperty("disabled", true);
		view.rerender(card("Reviewer"));
		expect(screen.getByText(args)).toBeDefined();
		fireEvent.click(approve);
		await waitFor(() =>
			expect(send).toHaveBeenCalledWith({ action: "ApproveAction", decision: { effectId: "action", digest: "tool-digest" } }),
		);
		expect(confirm.mock.calls[0]?.[0].description).toContain("Calculate");
	});

	it("requires a selected collection and confirmation of retention for the visible knowledge revision", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		const note = { revisionId: "revision", kind: "Hypothesis", contentHash: "exact-hash", createdAtUtc: 2 };
		const detail = {
			state: { ...state, status: "Paused", notes: [note] },
			workspaceId: "team",
			version: 5,
			knowledgeDestinations: ["FIELD"],
		};
		const card = (hash: string, pending = false) => (
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmKnowledge
					detail={
						pending
							? {
									...detail,
									state: {
										...detail.state,
										promotions: [
											{
												id: "pending",
												status: "Dispatching",
												claimedAtUtc: 3,
												release: { ...note, collectionId: "FIELD" },
											},
										],
									},
								}
							: detail
					}
					busy={false}
					send={send}
					revisionId="revision"
					contentHash={hash}
				/>
			</ConfirmContext.Provider>
		);
		const { wrapper } = createProvidersWrapper();
		const view = render(card("different"), { wrapper });
		const button = screen.getByRole("button", { name: "Publish to node knowledge" });
		expect(button).toHaveProperty("disabled", true);
		await chooseOption("Destination collection", "FIELD");
		expect(button).toHaveProperty("disabled", true);
		view.rerender(card("exact-hash", true));
		expect(button).toHaveProperty("disabled", true);
		expect(screen.getByText("Sending")).toBeDefined();
		view.rerender(card("exact-hash"));
		fireEvent.click(button);
		await waitFor(() => expect(confirm).toHaveBeenCalledOnce());
		expect(confirm.mock.calls[0]?.[0].description).toContain("FIELD");
		expect(confirm.mock.calls[0]?.[0].description).toContain("exact-hash");
		expect(send).not.toHaveBeenCalled();
		fireEvent.click(button);
		await waitFor(() =>
			expect(send).toHaveBeenCalledWith(
				{
					action: "Promote",
					knowledge: {
						revisionId: "revision",
						kind: "Hypothesis",
						contentHash: "exact-hash",
						collectionId: "FIELD",
						audience: "NodeKnowledge",
						retainCopy: true,
					},
				},
				expect.any(Function),
			),
		);
	});

	it("ties an approved child to the requested objective and exact parent version, and confirms retirement", async () => {
		const client = createTestQueryClient();
		client.setDefaultOptions({ queries: { staleTime: Number.POSITIVE_INFINITY, retry: false } });
		client.setQueryData(listAgentDefinitionsQueryKey(), { items: [] });
		client.setQueryData(listLocalModelsQueryKey(), { items: [] });
		client.setQueryData(getSwarmArtifactQueryKey({ path: { workspaceId: "team", revisionId: "revision" } }), {
			content: JSON.stringify({ action: "RequestChild", objective: "Collect samples" }),
		});
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		const detail = {
			workspaceId: "team",
			version: 4,
			state: { ...state, tasks: state.tasks.map((task) => ({ ...task, childRequest: "Pending", childDeadlineUtc: 200 })) },
		};
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmMembers detail={detail} busy={false} active={false} send={send} />
			</ConfirmContext.Provider>,
			{ queryClient: client },
		);
		expect(await screen.findByText("Collect samples")).toBeDefined();
		fireEvent.change(screen.getByRole("textbox", { name: "Child name for Author" }), { target: { value: "Helper" } });
		fireEvent.click(screen.getByRole("button", { name: "Approve child and share request" }));
		expect(send).toHaveBeenCalledWith({
			action: "Invite",
			taskId: "draft",
			invite: {
				definitionId: "shared",
				definitionVersion: 1,
				model: "model",
				label: "Helper",
				objective: "Collect samples",
				reasoningEffort: null,
			},
		});
		const retire = screen.getByRole("button", { name: "Retire Author" });
		fireEvent.click(retire);
		await waitFor(() => expect(confirm).toHaveBeenCalledOnce());
		expect(send).toHaveBeenCalledOnce();
		fireEvent.click(retire);
		await waitFor(() => expect(send).toHaveBeenCalledWith({ action: "Retire", participantId: "Author" }));
	});

	it("keeps the recipient and both message drafts through live updates while hiding stale deliveries", async () => {
		const session = { round: "2", tasks: "3", attempts: "2", plan: { roles: [] } };
		const deliveries = [{ id: "note", recipientId: "Reviewer", text: "Earlier note", sequence: 3 }];
		const snapshot = { ...state, session, deliveries };
		const { wrapper } = createProvidersWrapper();
		const view = render(workspaceAt(snapshot, 4), { wrapper });
		fireEvent.click(screen.getByRole("tab", { name: "Messages and access" }));
		await chooseOption("Recipient", "Reviewer");
		expect(screen.getByText("Earlier note")).toBeDefined();
		fireEvent.change(screen.getByRole("textbox", { name: /Note for the next turn/ }), { target: { value: "Review units" } });
		await chooseOption("Message type", "Environment");
		fireEvent.change(screen.getByRole("textbox", { name: "State key" }), { target: { value: "weather" } });
		const message = screen.getByRole("textbox", { name: "Message content" });
		fireEvent.change(message, { target: { value: "Bright sky" } });
		message.focus();
		const note = () => screen.getByRole("button", { name: "Send note" });
		const broadcast = () => screen.getByRole("button", { name: "Send message" });
		view.rerender(workspaceAt(snapshot, 4, 5));
		expect(screen.queryByText("Earlier note")).toBeNull();
		expect(note().hasAttribute("disabled")).toBe(true);
		expect(broadcast().hasAttribute("disabled")).toBe(true);
		expect(document.activeElement).toBe(message);
		view.rerender(workspaceAt({ ...snapshot, deliveries: [] }, 5));
		expect(screen.getByRole("combobox", { name: "Recipient" }).getAttribute("value")).toBe("Reviewer");
		expect(screen.getByDisplayValue("Review units")).toBeDefined();
		expect(screen.getByDisplayValue("weather")).toBeDefined();
		expect(screen.getByDisplayValue("Bright sky")).toBe(message);
		expect(note().hasAttribute("disabled")).toBe(false);
		expect(broadcast().hasAttribute("disabled")).toBe(false);
	});

	it("addresses a note to one participant and requires confirmation to revoke mid-turn", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmMailbox state={state} active={true} busy={false} send={send} />
			</ConfirmContext.Provider>,
		);
		fireEvent.change(screen.getByRole("textbox", { name: /Note for the next turn/ }), {
			target: { value: "  new instructions  " },
		});
		fireEvent.click(screen.getByRole("button", { name: "Send note" }));
		expect(send).toHaveBeenCalledWith(
			{ action: "Steer", text: "new instructions", participantId: "Author", inputTaskIds: [] },
			expect.any(Function),
		);
		const revoke = screen.getByRole("button", { name: "Revoke access to results from Reviewer" });
		fireEvent.click(revoke);
		await waitFor(() => expect(confirm).toHaveBeenCalledOnce());
		expect(send).toHaveBeenCalledOnce();
		fireEvent.click(revoke);
		await waitFor(() =>
			expect(send).toHaveBeenCalledWith(
				{ action: "Revoke", senderId: "Reviewer", participantId: "Author" },
				expect.any(Function),
			),
		);
	});

	it("adds pasted evidence privately without a grant or run command", () => {
		const send = vi.fn();
		const session = {
			round: "1",
			tasks: "2",
			attempts: "0",
			plan: { roles: [{ participantId: "Author", instruction: "Analyze" }] },
		};
		function Sources() {
			const upload = useUploadSwarmSource("team");
			return (
				<SwarmSources
					state={{ ...state, session }}
					workspaceId="team"
					version={3}
					stale={false}
					upload={upload}
					disabled={false}
					busy={false}
					send={send}
				/>
			);
		}
		renderWithProviders(<Sources />);
		const submit = screen.getByRole("button", { name: "Add privately" });
		expect(submit.hasAttribute("disabled")).toBe(true);
		fireEvent.change(screen.getByLabelText("Source label"), { target: { value: "Report" } });
		fireEvent.change(screen.getByLabelText("Text to analyze"), { target: { value: "Use 21 for this test." } });
		fireEvent.click(submit);
		expect(send).toHaveBeenCalledOnce();
		expect(send).toHaveBeenCalledWith(
			{ action: "AddSource", source: { kind: "Paste", name: "Report", text: "Use 21 for this test." } },
			expect.any(Function),
		);
	});

	it("withholds source previews during refresh and locks excerpt bounds after cancellation", async () => {
		const source = { ...sharedSource, mode: "Excerpt", start: 0, end: 10 };
		const session = { round: "2", plan: { roles: [] }, sources: [source] };
		const paused = { ...state, status: "Paused", session };
		const labels = ["First character, from zero", "End, exclusive"];
		api.getSwarmPart.mockResolvedValue({ data: { start: 0, text: "Guide text" } });
		const { wrapper } = createProvidersWrapper();
		const view = render(workspaceAt(paused, 1), { wrapper });
		fireEvent.click(screen.getByRole("tab", { name: "Sources" }));
		await screen.findByText("Guide text");
		for (const label of labels) {
			expect(screen.getByLabelText(label)).toHaveProperty("disabled", false);
		}

		api.getSwarmPart.mockClear();
		view.rerender(workspaceAt(paused, 2, 3));
		expect(screen.queryByText("Guide text")).toBeNull();
		expect(api.getSwarmPart).not.toHaveBeenCalled();
		view.rerender(workspaceAt({ ...paused, status: "Cancelled" }, 3));
		await screen.findByText("Guide text");
		expect(api.getSwarmPart).toHaveBeenCalledOnce();
		for (const label of labels) {
			expect(screen.getByLabelText(label)).toHaveProperty("disabled", true);
		}
	});

	it("retains a source draft and upload receipt through reconciliation and contention until the version is rejected", async () => {
		const failure = (status: number, detail: string) =>
			new ApiError(status, { type: "about:blank", title: "Error", status, detail });
		api.upload
			.mockRejectedValueOnce(failure(503, "Connection interrupted"))
			.mockRejectedValueOnce(failure(429, "Extractor busy"))
			.mockRejectedValueOnce(failure(409, "Version rejected"))
			.mockResolvedValueOnce({});
		api.getSwarmPart.mockResolvedValue({ data: { start: 0, text: "Protected excerpt" } });
		const panel = (version: number, notification = version) => {
			const sources = [
				{
					id: "doc",
					generation: "pin",
					name: "Guide",
					origin: "Paste",
					digest: "hash",
					partial: false,
					length: 17,
					bytes: 17,
					parts: 1,
					addedAtUtc: 1,
				},
			];
			const session = { round: "2", tasks: "2", attempts: "1", plan: { roles: [] }, sources };
			return workspaceAt({ ...state, status: "Paused", session }, version, notification);
		};
		const { wrapper } = createProvidersWrapper();
		const view = render(panel(2), { wrapper });
		const sources = screen.getByRole("tab", { name: "Sources" });
		fireEvent.click(sources);
		await screen.findByText("Protected excerpt");
		fireEvent.change(screen.getByLabelText("Source label"), { target: { value: "Report" } });
		fireEvent.change(screen.getByLabelText("Text to analyze"), { target: { value: "Draft text" } });
		const submit = () => screen.getByRole("button", { name: "Add privately" });
		expect(submit().hasAttribute("disabled")).toBe(false);
		view.rerender(panel(2, 3));
		expect(submit().hasAttribute("disabled")).toBe(true);
		expect(screen.queryByText("Protected excerpt")).toBeNull();
		view.rerender(panel(3));
		expect(screen.getByDisplayValue("Draft text")).toBeDefined();
		await chooseOption("Source type", "Local file");
		const file = new File(["Example"], "notes.txt", { type: "text/plain" });
		const input = view.container.querySelector('input[type="file"]') as HTMLInputElement;
		fireEvent.change(input, { target: { files: [file] } });
		fireEvent.click(submit());
		await screen.findByText("Connection interrupted");
		view.rerender(panel(3, 4));
		expect(submit().hasAttribute("disabled")).toBe(true);
		view.rerender(panel(4));
		fireEvent.click(submit());
		await screen.findByText("Extractor busy");
		fireEvent.click(screen.getByRole("tab", { name: "Tasks" }));
		fireEvent.click(sources);
		fireEvent.click(submit());
		await screen.findByText("Version rejected");
		view.rerender(panel(5));
		fireEvent.click(submit());
		await waitFor(() => expect(api.upload).toHaveBeenCalledTimes(4));
		const [first, retry, busy, fresh] = api.upload.mock.calls.map(([request]) => request.path);
		expect(first?.expectedVersion).toBe(3);
		expect(retry).toEqual(first);
		expect(busy).toEqual(first);
		expect(fresh?.expectedVersion).toBe(5);
		expect(fresh?.operationId).not.toBe(first?.operationId);
	});

	it("targets manual memory work to the selected participant without starting a round", () => {
		const send = vi.fn();
		const head = { id: "rev", number: 3, parentId: null, sequence: 7, sizeBytes: 100 };
		const session = {
			round: "3",
			tasks: "3",
			attempts: "3",
			plan: { roles: [{ participantId: "Author", instruction: "Write" }] },
		};
		const participants = state.participants.map((member) => ({ ...member, head }));
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
				<SwarmMemory state={{ ...state, session, participants }} workspaceId="team" version={8} disabled={false} send={send} />
			</ConfirmContext.Provider>,
		);
		expect(send).not.toHaveBeenCalled();
		fireEvent.click(screen.getByRole("button", { name: "Compact now" }));
		expect(send).toHaveBeenCalledWith({ action: "Compact", participantId: "Author" });
		fireEvent.click(screen.getByRole("button", { name: "Rebuild from originals" }));
		expect(send).toHaveBeenLastCalledWith({ action: "RebuildMemory", participantId: "Author" });
	});

	it("uses only the server's facts for this agent and removes revoked choices from an open draft", async () => {
		const role = { participantId: "Author", instruction: "Read", facts: [fact.id], checkFacts: true };
		const shared = { ...fact, audience: ["Author", "Reviewer"] };
		const facts = [shared, { ...shared, id: "another", key: "silver" }];
		const session = { round: "2", plan: { roles: [role] }, facts };
		const snapshot = { ...state, status: "Paused", session };
		const { wrapper } = createProvidersWrapper();
		const view = render(workspaceAt(snapshot, 5, 5, { Author: [fact.id, "another"] }), { wrapper });
		fireEvent.click(screen.getByRole("tab", { name: "Rounds" }));
		const check = screen.getByLabelText("Warn about incorrect version references in the answer");
		expect(check).toHaveProperty("checked", true);
		fireEvent.change(screen.getByLabelText("Assignment this round"), { target: { value: "Compare" } });

		view.rerender(workspaceAt(snapshot, 5, 5, { Author: ["another"], Reviewer: [fact.id] }));
		expect(screen.getByDisplayValue("Compare")).toBeTruthy();
		expect(screen.getByText(/Some earlier selections/)).toBeTruthy();
		expect(check).toHaveProperty("checked", false);
		expect(check).toHaveProperty("disabled", true);
		const choices = within(await openOptions("Confirmed values"));
		expect(await choices.findByRole("option", { name: /Environment.silver/, hidden: true })).toBeTruthy();
		expect(choices.queryByRole("option", { name: /Environment.gold/, hidden: true })).toBeNull();
		view.rerender(workspaceAt(snapshot, 5));
		expect(screen.queryByText(/Environment.silver/)).toBeNull();
		expect(screen.queryByText(/Environment.gold/)).toBeNull();
	});

	it("clears citation checks when the last input is removed and accepts earlier plans with orphaned checks", async () => {
		const send = vi.fn();
		const role = { participantId: "Author", instruction: "Read", requireReferences: true, checkFacts: true };
		const form = (selected: boolean) => {
			const session = {
				round: "1",
				plan: { roles: [{ ...role, sources: selected ? ["doc"] : [], facts: selected ? [fact.id] : [] }] },
				sources: [sharedSource],
				facts: [{ ...fact, audience: ["Author"] }],
			};
			const tasks = [{ id: "read", participantId: "Author", instruction: "Read", inputTaskIds: [], status: "Ready" }];
			return (
				<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
					<SwarmRounds
						version={selected ? 3 : 4}
						factIdsByParticipant={{ Author: [fact.id] }}
						state={{ ...state, status: "Paused", tasks, session }}
						send={send}
						disabled={false}
					/>
				</ConfirmContext.Provider>
			);
		};
		const { wrapper } = createProvidersWrapper();
		const view = render(form(true), { wrapper });
		for (const name of ["Documents for this assignment", "Confirmed values"]) {
			fireEvent.keyDown(screen.getByRole("combobox", { name }), { key: "Backspace" });
		}
		expect(screen.getByLabelText("Warn if a source marker is missing")).toHaveProperty("checked", false);
		expect(screen.getByLabelText("Warn about incorrect version references in the answer")).toHaveProperty("checked", false);
		const manual = () => screen.getByRole("button", { name: "Apply limits and run once" });
		expect(manual()).toHaveProperty("disabled", true);
		fireEvent.click(screen.getByRole("button", { name: "Save round assignments" }));
		expect(send).toHaveBeenCalledWith(
			{
				action: "PlanRound",
				plan: { roles: [{ ...role, sources: [], facts: [], requireReferences: false, checkFacts: false }] },
			},
			expect.any(Function),
		);
		view.rerender(form(false));
		expect(screen.queryByText(/Some earlier selections/)).toBeNull();
		expect(manual()).toHaveProperty("disabled", false);
		await chooseOption("Advancement", "Run until stopped");
		expect(screen.getByRole("button", { name: "Confirm automatic run" })).toHaveProperty("disabled", false);
	});

	it("allows remaining work after an input is withdrawn from a started round without repeating a stale plan", async () => {
		const send = vi.fn();
		const roles = [
			{ participantId: "Author", instruction: "Read", sources: ["removed"], facts: [fact.id] },
			{ participantId: "Reviewer", instruction: "Review" },
		];
		const session = { round: "2", plan: { roles }, facts: [{ ...fact, withdrawn: true }] };
		const tasks = [
			...state.tasks.map((task) => ({ ...task, attempts: 1 })),
			{ id: "review", participantId: "Reviewer", instruction: "Review", inputTaskIds: [], status: "Ready" },
		];
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
				<SwarmRounds version={6} state={{ ...state, status: "Paused", tasks, session }} send={send} disabled={false} />
			</ConfirmContext.Provider>,
		);
		expect(screen.getByText(/Some earlier selections/)).toBeTruthy();
		expect(screen.getByRole("button", { name: "Save round assignments" })).toHaveProperty("disabled", true);
		fireEvent.change(screen.getByLabelText("Total rounds"), { target: { value: "9" } });
		fireEvent.click(screen.getByRole("button", { name: "Apply limits and run once" }));
		expect(send).toHaveBeenCalledWith({ action: "RunRounds", limits: { mode: "Manual", rounds: "9" } });
		await chooseOption("Advancement", "Run until stopped");
		expect(screen.getByRole("button", { name: "Confirm automatic run" })).toHaveProperty("disabled", true);
	});

	it("asks before a manual limit update discards the next round draft", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		const session = { round: "1", plan: { roles: [{ participantId: "Author", instruction: "Review" }] } };
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmRounds version={4} state={{ ...state, status: "Completed", session }} send={send} disabled={false} />
			</ConfirmContext.Provider>,
		);
		fireEvent.change(screen.getByLabelText("Assignment this round"), { target: { value: "Review figures" } });
		fireEvent.change(screen.getByLabelText("Total rounds"), { target: { value: "9" } });
		const update = screen.getByRole("button", { name: "Update limits" });
		fireEvent.click(update);
		await waitFor(() =>
			expect(confirm).toHaveBeenCalledWith(expect.objectContaining({ confirmationText: "Discard edits and update limits" })),
		);
		expect(send).not.toHaveBeenCalled();
		expect(screen.getByDisplayValue("Review figures")).toBeDefined();
		expect(screen.getByDisplayValue("9")).toBeDefined();
		fireEvent.click(update);
		await waitFor(() => expect(send).toHaveBeenCalledWith({ action: "RunRounds", limits: { mode: "Manual", rounds: "9" } }));
		expect(send).toHaveBeenCalledOnce();
	});

	it("refreshes the saved plan on another tab's edit and blocks automatic consent for a draft", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValue(false);
		const form = (version: number, instruction: string) => (
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmRounds
					version={version}
					state={{
						...state,
						session: { round: "1", tasks: "1", attempts: "1", plan: { roles: [{ participantId: "Author", instruction }] } },
					}}
					send={send}
					disabled={false}
				/>
			</ConfirmContext.Provider>
		);
		const { wrapper } = createProvidersWrapper();
		const view = render(form(4, "First task"), { wrapper });
		await chooseOption("Advancement", "Run until stopped");
		fireEvent.change(screen.getByLabelText("Assignment this round"), { target: { value: "Private draft" } });
		expect(screen.getByRole("button", { name: "Confirm automatic run" }).hasAttribute("disabled")).toBe(true);
		view.rerender(form(5, "Changed in another tab"));
		expect(screen.queryByDisplayValue("Private draft")).toBeNull();
		expect(screen.getByDisplayValue("Changed in another tab")).toBeTruthy();
		await chooseOption("Advancement", "Run until stopped");
		fireEvent.click(screen.getByRole("button", { name: "Confirm automatic run" }));
		await waitFor(() =>
			expect(confirm).toHaveBeenCalledWith(
				expect.objectContaining({ description: expect.stringContaining("Changed in another tab") }),
			),
		);
		expect(send).not.toHaveBeenCalled();
	});

	it.each(["Denied", "Revoked", "Approved", "Proposed"])("uses %s decision history when ending a round", (status) => {
		const session = {
			round: "1",
			tasks: "1",
			attempts: "0",
			plan: { roles: [{ participantId: "Author", instruction: "Write" }] },
		};
		const task = { id: "unfinished", participantId: "Author", instruction: "Write", inputTaskIds: [], status: "Ready" };
		const denied = {
			request: { kind: "Tool", target: "Calculate", taskId: task.id },
			id: "request",
			participantId: "Author",
			destination: "Local",
			audience: "Owner",
			lineage: [],
			createdAtUtc: 1,
			expiresAtUtc: 60,
			digest: "request-digest",
			status,
		};
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
				<SwarmRounds
					version={5}
					state={{ ...state, status: "Paused", session, tasks: [task], effects: [denied] }}
					disabled={false}
					send={vi.fn()}
				/>
			</ConfirmContext.Provider>,
		);
		expect(screen.getByRole("button", { name: "End this round" }).hasAttribute("disabled")).toBe(
			status === "Proposed" || status === "Approved",
		);
		expect(screen.getByRole("button", { name: "Save round assignments" }).hasAttribute("disabled")).toBe(true);
	});

	it("withdraws unfinished work only after confirmation and removes unavailable selections from a new plan", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		const session = {
			round: "1",
			tasks: "1",
			attempts: "1",
			plan: { roles: [{ participantId: "Author", instruction: "Read", sources: ["removed"], requireReferences: true }] },
		};
		const pending = {
			id: "unfinished",
			participantId: "Author",
			instruction: "Read",
			inputTaskIds: [],
			status: "Interrupted",
			attempts: 1,
		};
		const form = (ended: boolean) => (
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmRounds
					version={ended ? 6 : 5}
					state={{
						...state,
						session,
						status: ended ? "Completed" : "Paused",
						tasks: [ended ? { ...pending, status: "Withdrawn" } : pending],
					}}
					send={send}
					disabled={false}
				/>
			</ConfirmContext.Provider>
		);
		const { wrapper } = createProvidersWrapper();
		const view = render(form(false), { wrapper });
		const end = screen.getByRole("button", { name: "End this round" });
		fireEvent.click(end);
		await waitFor(() => expect(confirm).toHaveBeenCalledOnce());
		expect(send).not.toHaveBeenCalled();
		fireEvent.click(end);
		await waitFor(() => expect(send).toHaveBeenCalledWith({ action: "EndRound" }));
		view.rerender(form(true));
		expect(screen.getByText(/Some earlier selections/)).toBeTruthy();
		const next = screen.getByRole("button", { name: "Prepare next round" });
		next.focus();
		fireEvent.click(next);
		expect(send).toHaveBeenLastCalledWith(
			{
				action: "NextRound",
				plan: { roles: [expect.objectContaining({ sources: [], requireReferences: false })] },
			},
			expect.any(Function),
		);
		view.rerender(form(false));
		send.mock.lastCall?.[1]();
		expect(document.activeElement).toBe(screen.getByRole("region", { name: "Rounds" }));
	});

	it("shows session totals and sends finished rounds to the round controls", () => {
		const session = { round: "80", tasks: "160", attempts: "238", limits: { mode: "Open" }, plan: { roles: [] } };
		live.hub.mockReturnValue({ connected: true, frames: {}, version: 400 });
		live.workspace.mockReturnValue({
			data: {
				workspaceId: "team",
				version: 400,
				state: { ...state, attempts: 2, status: "Paused", reason: "ReviewDue", session },
			},
		});
		readings.models.mockReturnValue({ isError: true });
		readings.resources.mockReturnValue({ isError: true });
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
				<SwarmWorkspace workspaceId="team" />
			</ConfirmContext.Provider>,
		);
		expect(screen.getByText("Round 80 · Tasks 160 · Attempts 238")).toBeTruthy();
		expect(screen.queryByText(/of 32 attempts/)).toBeNull();
		expect(screen.queryByRole("button", { name: "Resume" })).toBeNull();
		expect(screen.getByText(/This round has ended/)).toBeTruthy();
		expect(screen.getByRole("tab", { name: "Rounds" })).toBeTruthy();
	});

	it("shows the remaining work from saved limits with exact counters", () => {
		const session = {
			round: "2",
			tasks: "4",
			attempts: "6",
			limits: { mode: "Limited", rounds: "9007199254740995", tasks: "4", attempts: "9" },
			plan: { roles: [{ participantId: "Author", instruction: "Write" }] },
		};
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
				<SwarmRounds version={5} state={{ ...state, session }} send={vi.fn()} disabled={true} />
			</ConfirmContext.Provider>,
		);
		expect(
			screen.getByText("Further rounds allowed 9007199254740993 · New assignments allowed 0 · Attempts left 3"),
		).toBeTruthy();
	});

	it("requires an explicit confirmation to run an open session and preserves exact limits", async () => {
		const send = vi.fn();
		const confirm = vi.fn().mockResolvedValueOnce(false).mockResolvedValueOnce(true);
		const session = {
			round: "2",
			tasks: "4",
			attempts: "3",
			plan: { roles: [{ participantId: "Author", instruction: "Write" }] },
		};
		renderWithProviders(
			<ConfirmContext.Provider value={{ confirm }}>
				<SwarmRounds version={5} state={{ ...state, session }} send={send} disabled={false} />
			</ConfirmContext.Provider>,
		);
		await chooseOption("Advancement", "Repeat with limits");
		const submit = screen.getByRole("button", { name: "Confirm automatic run" });
		expect(submit.hasAttribute("disabled")).toBe(true);
		fireEvent.change(screen.getByLabelText("Total rounds"), { target: { value: "9007199254740993" } });
		fireEvent.click(submit);
		await waitFor(() => expect(confirm).toHaveBeenCalledOnce());
		expect(send).not.toHaveBeenCalled();
		await chooseOption("Advancement", "Run until stopped");
		fireEvent.click(submit);
		await waitFor(() =>
			expect(send).toHaveBeenCalledWith({ action: "RunRounds", limits: expect.objectContaining({ mode: "Open" }) }),
		);
		expect(send.mock.calls[0]?.[0].limits.rounds).toBeUndefined();
	});

	it("opens only the latest committed page and fetches older events on request", async () => {
		renderWithProviders(<SwarmEvents state={state} workspaceId="team" version={65} />);
		expect(await screen.findByText("#65")).toBeDefined();
		expect(screen.queryByText("#1")).toBeNull();
		expect(screen.queryByText("#66")).toBeNull();
		expect(screen.getAllByText("Turn started")).toHaveLength(64);
		expect(api.listSwarmEvents.mock.calls.map(([arg]) => arg.query.after)).toEqual([1]);
		fireEvent.click(screen.getByRole("button", { name: "Older events" }));
		expect(await screen.findByText("#1")).toBeDefined();
		expect(screen.queryByText("#2")).toBeNull();
		expect(api.listSwarmEvents.mock.calls.map(([arg]) => arg.query.after)).toEqual([1, 0]);
	});
});
