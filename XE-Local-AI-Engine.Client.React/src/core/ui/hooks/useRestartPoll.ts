import { useCallback, useEffect, useRef, useState } from "react";

// Interval (ms) between health-live polls while waiting for the server to come back.
const HEALTH_POLL_INTERVAL_MS = 2000;
// Maximum time (ms) to wait for the server to recover before giving up.
const HEALTH_POLL_TIMEOUT_MS = 60_000;

export type RestartPollStatus = "idle" | "restarting" | "ready" | "timedOut";

export interface RestartPollOptions {
	/** The URL probed until it answers ok. Default `/health/live`. */
	readonly probePath?: string;
}

/**
 * Waits for a node that was told to restart: polls `/health/live` (or `probePath`), and once it answers asks `isBack` whether the
 * answering host is the NEW one (the old host can stay healthy while it shuts down), then reloads the page. Shared by
 * the app update and the pending-restart banner so both restarts behave the same.
 */
export function useRestartPoll(): {
	status: RestartPollStatus;
	start: (isBack: () => Promise<boolean>, options?: RestartPollOptions) => void;
} {
	const [status, setStatus] = useState<RestartPollStatus>("idle");
	// Aborted by the unmount. Made in the setup, so StrictMode's replay gets a live one again; the callers await their
	// restart mutation before `start`, and an unmount inside that await must still leave nothing armed.
	const lifetimeRef = useRef<AbortController | null>(null);
	// The running operation: a second `start` aborts it so its pending probe can neither reload nor re-arm.
	const operationRef = useRef<AbortController | null>(null);

	useEffect(() => {
		const lifetime = new AbortController();
		lifetimeRef.current = lifetime;
		return () => lifetime.abort();
	}, []);

	const start = useCallback((isBack: () => Promise<boolean>, options?: RestartPollOptions) => {
		const lifetime = lifetimeRef.current;
		if (lifetime === null || lifetime.signal.aborted) {
			return;
		}
		operationRef.current?.abort();
		const operation = new AbortController();
		operationRef.current = operation;
		const signal = AbortSignal.any([lifetime.signal, operation.signal]);
		const startedAt = Date.now();
		const probePath = options?.probePath ?? "/health/live";
		let timer: ReturnType<typeof setTimeout> | undefined;
		signal.addEventListener("abort", () => clearTimeout(timer), { once: true });
		const schedule = () => {
			if (!signal.aborted) {
				timer = setTimeout(() => {
					poll();
				}, HEALTH_POLL_INTERVAL_MS);
			}
		};
		const poll = async () => {
			if (Date.now() - startedAt > HEALTH_POLL_TIMEOUT_MS) {
				setStatus("timedOut");
				return;
			}
			try {
				const response = await fetch(probePath, { cache: "no-store", signal });
				if (signal.aborted) {
					return;
				}
				const back = response.ok && (await isBack());
				if (signal.aborted) {
					return;
				}
				if (back) {
					setStatus("ready");
					window.location.reload();
					return;
				}
			} catch {
				// Server still down, or the operation was aborted: `schedule` re-arms only a live one.
			}
			schedule();
		};
		setStatus("restarting");
		schedule();
	}, []);

	return { status, start };
}
