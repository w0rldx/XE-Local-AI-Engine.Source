// @vitest-environment jsdom

import { act, renderHook } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { useRestartPoll } from "@/core/ui/hooks/useRestartPoll";

const ok = { ok: true } as Response;

function deferredConfirmation(): { promise: Promise<boolean>; resolve: (back: boolean) => void } {
	let resolve: (back: boolean) => void = () => undefined;
	const promise = new Promise<boolean>((settle) => {
		resolve = settle;
	});
	return { promise, resolve };
}

describe("useRestartPoll", () => {
	let reload: ReturnType<typeof vi.fn<() => void>>;

	beforeEach(() => {
		vi.useFakeTimers();
		reload = vi.fn<() => void>();
		vi.spyOn(window, "location", "get").mockReturnValue({ ...window.location, reload });
	});

	afterEach(() => {
		vi.useRealTimers();
		vi.restoreAllMocks();
	});

	// One probe every 2 s; the async advance lets each probe's await settle before the next timer fires.
	async function poll(times: number): Promise<void> {
		await act(async () => {
			await vi.advanceTimersByTimeAsync(2000 * times);
		});
	}

	it("reloads on the first healthy answer the caller confirms, by default on /health/live", async () => {
		const fetchSpy = vi.spyOn(globalThis, "fetch").mockResolvedValue(ok);
		const { result } = renderHook(() => useRestartPoll());

		act(() => result.current.start(async () => true));
		await poll(1);

		expect(fetchSpy).toHaveBeenCalledWith("/health/live", { cache: "no-store", signal: expect.any(AbortSignal) });
		expect(reload).toHaveBeenCalledOnce();
		expect(result.current.status).toBe("ready");
	});

	it("probes the given path and keeps polling while the answering host is not the new one", async () => {
		const fetchSpy = vi.spyOn(globalThis, "fetch").mockResolvedValue(ok);
		const isBack = vi.fn<() => Promise<boolean>>().mockResolvedValueOnce(false).mockResolvedValue(true);
		const { result } = renderHook(() => useRestartPoll());

		act(() => result.current.start(isBack, { probePath: "/probe" }));
		await poll(1);

		expect(fetchSpy).toHaveBeenCalledWith("/probe", { cache: "no-store", signal: expect.any(AbortSignal) });
		expect(reload).not.toHaveBeenCalled();
		expect(result.current.status).toBe("restarting");

		await poll(1);

		expect(reload).toHaveBeenCalledOnce();
	});

	it("drops a confirmation that lands after unmount: no reload, no timer", async () => {
		vi.spyOn(globalThis, "fetch").mockResolvedValue(ok);
		const confirmation = deferredConfirmation();
		const { result, unmount } = renderHook(() => useRestartPoll());

		act(() => result.current.start(() => confirmation.promise));
		await poll(1);
		unmount();
		confirmation.resolve(true);
		await poll(1);

		expect(reload).not.toHaveBeenCalled();
		expect(vi.getTimerCount()).toBe(0);
	});

	// The callers await their restart mutation and only then call `start`: an unmount inside that await must win.
	it("arms nothing when start arrives after unmount", async () => {
		const fetchSpy = vi.spyOn(globalThis, "fetch").mockResolvedValue(ok);
		const { result, unmount } = renderHook(() => useRestartPoll());
		const { start } = result.current;

		unmount();
		start(async () => true);
		await poll(2);

		expect(fetchSpy).not.toHaveBeenCalled();
		expect(vi.getTimerCount()).toBe(0);
		expect(reload).not.toHaveBeenCalled();
	});

	it("a second start abandons the first: its late confirmation neither reloads nor re-arms", async () => {
		vi.spyOn(globalThis, "fetch").mockResolvedValue(ok);
		const first = deferredConfirmation();
		const second = vi.fn<() => Promise<boolean>>().mockResolvedValue(false);
		const { result } = renderHook(() => useRestartPoll());

		act(() => result.current.start(() => first.promise));
		await poll(1);
		act(() => result.current.start(second));
		first.resolve(true);
		await poll(1);

		expect(reload).not.toHaveBeenCalled();
		expect(second).toHaveBeenCalledOnce();
		expect(vi.getTimerCount()).toBe(1);
	});
});
