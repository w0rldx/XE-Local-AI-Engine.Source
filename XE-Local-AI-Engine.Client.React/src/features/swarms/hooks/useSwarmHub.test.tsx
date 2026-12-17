// @vitest-environment jsdom

import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, cleanup, renderHook, waitFor } from "@testing-library/react";
import type { ReactNode } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { GetSwarmResponse } from "@/core/api/generated";
import { getSwarmQueryKey } from "@/core/api/generated/@tanstack/react-query.gen";
import { useSwarmHub, visibleAnswer } from "@/features/swarms/hooks/useSwarmHub";

const hub = vi.hoisted(() => {
	const listeners = new Map<string, (frame: unknown) => void>();
	const connection = {
		state: "Connected",
		on: (name: string, handler: (frame: unknown) => void) => listeners.set(name, handler),
		off: (name: string) => listeners.delete(name),
		invoke: vi.fn(async (..._args: unknown[]): Promise<unknown> => undefined),
	};
	const handle = {
		connection,
		whenStarted: Promise.resolve(),
		onReconnected: vi.fn((_handler: () => void) => vi.fn()),
		onReconnecting: vi.fn((_handler: () => void) => vi.fn()),
		onClosed: vi.fn(),
		release: vi.fn(),
	};
	return { acquire: vi.fn(() => handle), handle, listeners };
});
vi.mock("@/core/api/signalr/SharedHubConnection", () => ({ acquireHubConnection: hub.acquire }));

const frame = {
	workspaceId: "workspace",
	version: 4,
	attemptId: "attempt",
	invocationId: "turn",
	participantId: "author",
	taskId: "draft",
	fragment: 2,
	text: "answer",
	channel: "answer",
};
const detail: GetSwarmResponse = {
	workspaceId: "workspace",
	version: 4,
	state: {
		title: "Team",
		model: "model",
		assignment: "Write",
		grants: [],
		participants: [],
		tasks: [
			{
				id: "draft",
				participantId: "author",
				instruction: "Write",
				inputTaskIds: [],
				status: "Running",
				invocationId: "turn",
				attemptId: "attempt",
			},
		],
	},
};
afterEach(cleanup);

describe("Swarm answer stream", () => {
	it("only displays channel, workspace, participant, task and turn matches while running", () => {
		expect(visibleAnswer(frame, detail)?.text).toBe("answer");
		for (const key of ["workspaceId", "participantId", "taskId", "invocationId", "attemptId", "channel"]) {
			expect(visibleAnswer({ ...frame, [key]: "other" }, detail)).toBeUndefined();
		}
		expect(
			visibleAnswer(frame, {
				...detail,
				state: { ...detail.state, tasks: detail.state.tasks.map((task) => ({ ...task, status: "Cancelled" })) },
			}),
		).toBeUndefined();
	});

	it("hides an in-flight answer after the source it used expires", () => {
		const tasks = detail.state.tasks.map((task) => ({ ...task, access: { sources: ["pin"] } }));
		const visible = (stale: boolean) => {
			const sources = [
				{
					id: "doc",
					name: "Guide",
					origin: "Knowledge",
					digest: "digest",
					generation: "pin",
					stale,
					length: 10,
					bytes: 10,
					parts: 1,
					partial: false,
					addedAtUtc: 20,
				},
			];
			const session = { round: "1", tasks: "1", attempts: "1", plan: { roles: [] }, sources };
			return visibleAnswer(frame, { ...detail, state: { ...detail.state, tasks, session } });
		};
		expect(visible(false)?.text).toBe("answer");
		expect(visible(true)).toBeUndefined();
	});

	it("joins from the durable cursor, ignores late fragments and rehydrates after a dropped transport", async () => {
		const client = new QueryClient();
		const { connection, onReconnecting, onReconnected, release } = hub.handle;
		const key = getSwarmQueryKey({ path: { workspaceId: "workspace" } });
		client.setQueryData(key, detail);
		const subscription = { workspaceId: "workspace", live: frame, lastSequence: 6 };
		connection.invoke.mockResolvedValue(subscription);
		const { result, unmount } = renderHook(() => useSwarmHub("workspace"), {
			wrapper: ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>,
		});
		await waitFor(() => expect(result.current.connected).toBe(true));
		expect(hub.acquire).toHaveBeenCalledWith("swarms/hub");
		expect(connection.invoke).toHaveBeenCalledWith("SubscribeWorkspace", "workspace", 4);
		expect(result.current.frames["draft"]?.text).toBe("answer");
		act(() => {
			const emit = hub.listeners.get("SwarmChanged");
			emit?.({ ...frame, fragment: 3, text: "new" });
			emit?.({ ...frame, taskId: "review", attemptId: "other", version: 5, text: "second" });
			emit?.({ ...frame, fragment: 1, text: "old" });
			emit?.({ ...frame, workspaceId: "other", version: 50, text: "private" });
		});
		expect(result.current.frames["draft"]?.text).toBe("new");
		expect(result.current.frames["review"]?.text).toBe("second");
		expect(result.current.version).toBe(6);
		act(() => onReconnecting.mock.calls[0]?.[0]());
		expect(result.current.connected).toBe(false);
		expect(result.current.frames).toEqual({});
		client.setQueryData(key, { ...detail, version: 6 });
		connection.invoke.mockResolvedValue({
			...subscription,
			live: null,
			liveAttempts: [frame, { ...frame, taskId: "review", attemptId: "other", text: "restored" }],
			lastSequence: 80,
		});
		act(() => onReconnected.mock.calls[0]?.[0]());
		await waitFor(() => expect(result.current.version).toBe(80));
		expect(result.current.frames["review"]?.text).toBe("restored");
		expect(result.current.frames["draft"]?.text).toBe("answer");
		expect(connection.invoke).toHaveBeenCalledWith("SubscribeWorkspace", "workspace", 6);
		unmount();
		expect(connection.invoke).toHaveBeenCalledWith("UnsubscribeWorkspace", "workspace");
		expect(hub.listeners.size).toBe(0);
		expect(release).toHaveBeenCalledOnce();
		client.clear();
	});
});
