import { HubConnectionState } from "@microsoft/signalr";
import { useEffect, useLayoutEffect, useRef } from "react";
import { z } from "zod";

import { acquireHubConnection } from "@/core/api/signalr/SharedHubConnection";
import { joinHubGroup } from "@/core/api/signalr/SharedHubGroups";

export const runStreamEventSchema = z.object({
	runId: z.string(),
	sequence: z.number(),
	// Every member of the server's TrainingRunEventKind, or the frame is dropped: "Export" rides this stream because the
	// run's own status never moves for an export, and the two Evaluation kinds because an evaluation rides its run's
	// group rather than one of its own. scripts/CheckSignalrProxySync.mjs holds this list to the C# enum.
	kind: z.enum(["State", "Phase", "Progress", "Artifact", "Error", "EvaluationState", "EvaluationProgress", "Export"]),
	payload: z.object({
		state: z.string().nullish(),
		phase: z.string().nullish(),
		step: z.number().nullish(),
		totalSteps: z.number().nullish(),
		epoch: z.number().nullish(),
		loss: z.number().nullish(),
		learningRate: z.number().nullish(),
		vramBytes: z.number().nullish(),
		message: z.string().nullish(),
		runVersion: z.number().nullish(),
		/** Evaluation frames only: samples the model provider failed on, which are neither passed nor judged. */
		erroredCount: z.number().nullish(),
	}),
});

const runStreamReplayResetSchema = z.object({
	runId: z.string(),
	latestSequence: z.number(),
	runVersion: z.number(),
});

export type RunStreamEvent = z.infer<typeof runStreamEventSchema>;

/** One sequenced stream's hub and wire shape: `idOf` reads the subscribed id from an event or a replay reset. */
export interface RunStreamChannel<TEvent extends { sequence: number }, TReset extends { latestSequence: number }> {
	hubPath: string;
	eventName: string;
	replayResetName: string;
	eventSchema: z.ZodType<TEvent>;
	resetSchema: z.ZodType<TReset>;
	idOf: (frame: TEvent | TReset) => string;
}

/** The run hub, which training runs and Model Lab experiments share. */
export const trainingRunStream: RunStreamChannel<RunStreamEvent, z.infer<typeof runStreamReplayResetSchema>> = {
	hubPath: "training/runs/hub",
	eventName: "trainingRun.event",
	replayResetName: "trainingRun.replayReset",
	eventSchema: runStreamEventSchema,
	resetSchema: runStreamReplayResetSchema,
	idOf: (frame) => frame.runId,
};

export interface RunStreamHandlers<TEvent> {
	/** An event past the cursor. `gap` means sequences were skipped, so the view may lack what they carried. */
	onEvent: (event: TEvent, gap: boolean) => void;
	/** Only the HTTP snapshot can be trusted now: the server pushed a replay reset, or it refused the subscription. */
	onResync: () => void;
	/** True once the hub accepted this subscription; false while it is starting, reconnecting, closed or refused. */
	onLiveChange?: (live: boolean) => void;
}

/**
 * One id's sequenced stream on a channel's hub. `Subscribe(id, afterSeq)` replays what a reconnect missed, and the
 * cursor drops an out-of-order or duplicate event. What an event means is the caller's.
 */
export function useRunStreamSubscription<TEvent extends { sequence: number }, TReset extends { latestSequence: number }>(
	channel: RunStreamChannel<TEvent, TReset>,
	runId: string | null,
	handlers: RunStreamHandlers<TEvent>,
): void {
	const cursorRef = useRef(0);
	const handlersRef = useRef(handlers);
	useLayoutEffect(() => {
		handlersRef.current = handlers;
	});

	useEffect(() => {
		cursorRef.current = 0;
		if (!runId) {
			return;
		}

		const hub = acquireHubConnection(channel.hubPath);
		const { connection } = hub;
		let disposed = false;

		const eventHandler = (value: unknown): void => {
			const parsed = channel.eventSchema.safeParse(value);
			if (disposed || !parsed.success || channel.idOf(parsed.data) !== runId || parsed.data.sequence <= cursorRef.current) {
				return;
			}
			const gap = parsed.data.sequence !== cursorRef.current + 1;
			cursorRef.current = parsed.data.sequence;
			handlersRef.current.onEvent(parsed.data, gap);
		};
		const resetHandler = (value: unknown): void => {
			const parsed = channel.resetSchema.safeParse(value);
			if (parsed.success && channel.idOf(parsed.data) === runId) {
				cursorRef.current = parsed.data.latestSequence;
				handlersRef.current.onResync();
			}
		};

		connection.on(channel.eventName, eventHandler);
		connection.on(channel.replayResetName, resetHandler);
		const degrade = (): void => {
			if (!disposed) {
				handlersRef.current.onLiveChange?.(false);
			}
		};
		const subscribe = (): void => {
			if (disposed) {
				return;
			}
			if (connection.state !== HubConnectionState.Connected) {
				degrade();
				return;
			}
			connection
				.invoke("Subscribe", runId, cursorRef.current)
				.then(() => {
					if (!disposed) {
						handlersRef.current.onLiveChange?.(true);
					}
				})
				.catch(() => {
					degrade();
					handlersRef.current.onResync();
				});
		};
		hub.onReconnecting(degrade);
		hub.onClosed(degrade);
		// The operations feed may hold this id's group on the same connection; only the last holder leaves it.
		const leave = joinHubGroup(hub, ["Unsubscribe", runId], subscribe);
		hub.whenStarted.catch(degrade);

		return () => {
			disposed = true;
			handlersRef.current.onLiveChange?.(false);
			connection.off(channel.eventName, eventHandler);
			connection.off(channel.replayResetName, resetHandler);
			leave();
			hub.release();
		};
	}, [channel, runId]);
}
