// @vitest-environment jsdom

import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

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
import { SwarmFiles } from "@/features/swarms/components/SwarmFiles";
import { SwarmKnowledge } from "@/features/swarms/components/SwarmKnowledge";
import { SwarmMailbox } from "@/features/swarms/components/SwarmMailbox";
import { SwarmMembers } from "@/features/swarms/components/SwarmMembers";
import { SwarmResources } from "@/features/swarms/components/SwarmResources";
import { nextCommand, type SwarmState } from "@/features/swarms/models/SwarmModels";
import { chooseOption } from "@/test/ChooseOption";
import { createProvidersWrapper, createTestQueryClient, renderWithProviders } from "@/test/RenderWithProviders";

const api = vi.hoisted(() => ({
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
afterEach(cleanup);

describe("Swarm Studio", () => {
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

	it("loads the full committed log over page boundaries without accepting a future sequence", async () => {
		renderWithProviders(<SwarmEvents state={state} workspaceId="team" version={65} />);
		expect(await screen.findByText("#65")).toBeDefined();
		expect(await screen.findByText("#1")).toBeDefined();
		expect(screen.getAllByText("Turn started")).toHaveLength(65);
		expect(screen.queryByText("#66")).toBeNull();
		expect(api.listSwarmEvents.mock.calls.map(([arg]) => arg.query.after)).toEqual([0, 64]);
	});
});
