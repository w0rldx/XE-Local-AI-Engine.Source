// @vitest-environment jsdom

import { act, cleanup, renderHook, waitFor } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";

import { useSwarmSummary } from "@/features/swarms/hooks/useSwarmSummary";

interface Observer {
	next: (delta: string) => void;
	complete: () => void;
	error: () => void;
}

const hub = vi.hoisted(() => {
	const dispose = vi.fn();
	const release = vi.fn();
	const subscribe = vi.fn((_observer: Observer) => ({ dispose }));
	const stream = vi.fn(() => ({ subscribe }));
	const onReconnecting = vi.fn((_callback: () => void) => vi.fn());
	const connection = { state: "Connected", stream };
	return {
		subscribe,
		stream,
		dispose,
		release,
		onReconnecting,
		acquire: vi.fn(() => ({
			connection,
			release,
			whenStarted: Promise.resolve(),
			onClosed: vi.fn(),
			onReconnecting,
		})),
	};
});
vi.mock("@/core/api/signalr/SharedHubConnection", () => ({ acquireHubConnection: hub.acquire }));

afterEach(cleanup);

it("subscribes only on opt-in, discards late text and requires a fresh decision after disconnection", async () => {
	const { result, unmount } = renderHook(() => useSwarmSummary("team", "attempt"));
	expect(hub.acquire).not.toHaveBeenCalled();
	act(() => result.current.toggle());
	await waitFor(() => expect(hub.subscribe).toHaveBeenCalledOnce());
	expect(hub.stream).toHaveBeenCalledWith("WatchSummary", "team", "attempt");
	const first = hub.subscribe.mock.calls[0]?.[0];
	act(() => {
		first?.next("New ");
		first?.next("progress");
	});
	expect(result.current.text).toBe("New progress");
	act(() => hub.onReconnecting.mock.calls[0]?.[0]());
	act(() => first?.next("late"));
	expect(result.current.text).toBeNull();
	expect(hub.dispose).toHaveBeenCalledOnce();
	expect(hub.release).toHaveBeenCalledOnce();
	act(() => result.current.toggle());
	await waitFor(() => expect(hub.subscribe).toHaveBeenCalledTimes(2));
	expect(result.current.text).toBe("");
	act(() => {
		first?.next("old");
		hub.subscribe.mock.calls[1]?.[0].next("fresh");
	});
	expect(result.current.text).toBe("fresh");
	act(() => hub.subscribe.mock.calls[1]?.[0].complete());
	expect(result.current.text).toBeNull();
	act(() => result.current.toggle());
	await waitFor(() => expect(hub.subscribe).toHaveBeenCalledTimes(3));
	act(() => result.current.toggle());
	expect(hub.dispose).toHaveBeenCalledTimes(3);
	expect(result.current.text).toBeNull();
	unmount();
	expect(hub.release).toHaveBeenCalledTimes(3);
});
