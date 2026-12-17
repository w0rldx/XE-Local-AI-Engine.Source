import { HubConnectionState } from "@microsoft/signalr";
import { useQueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";

import type { GetSwarmResponse } from "@/core/api/generated";
import { getSwarmQueryKey } from "@/core/api/generated/@tanstack/react-query.gen";
import { acquireHubConnection } from "@/core/api/signalr/SharedHubConnection";
import { joinHubGroup } from "@/core/api/signalr/SharedHubGroups";

interface SwarmUpdate {
	workspaceId: string;
	version: number;
	participantId?: string | null;
	taskId?: string | null;
	attemptId?: string | null;
	invocationId?: string | null;
	fragment: number;
	slot?: number | null;
	totalSwarmSlots?: number | null;
	channel?: string | null;
	text?: string | null;
}

interface Subscription {
	workspaceId: string;
	lastSequence: number;
	live: SwarmUpdate | null;
	liveAttempts?: SwarmUpdate[];
}

export function visibleAnswer(update: SwarmUpdate | undefined, detail: GetSwarmResponse) {
	if (!update || update.workspaceId !== detail.workspaceId || update.channel !== "answer" || !update.text || !update.attemptId) {
		return undefined;
	}
	const task = detail.state.tasks.find((candidate) => candidate.id === update.taskId);
	if (
		task?.status === "Running" &&
		task.attemptId === update.attemptId &&
		task.participantId === update.participantId &&
		task.invocationId === update.invocationId &&
		!task.access?.sources?.some(
			(id) => !detail.state.session?.sources?.some((source) => source.generation === id && !source.stale),
		) &&
		!task.access?.authors?.some((id) => !detail.state.participants.some((member) => member.id === id && !member.retired))
	) {
		return { taskId: task.id, text: update.text, slot: update.slot, capacity: update.totalSwarmSlots };
	}
	return undefined;
}

export function useSwarmHub(workspaceId: string) {
	const client = useQueryClient();
	const [connected, setConnected] = useState(false);
	const [frames, setFrames] = useState<Record<string, SwarmUpdate>>({});
	const [version, setVersion] = useState(0);

	useEffect(() => {
		const hub = acquireHubConnection("swarms/hub");
		const { connection } = hub;
		const queryKey = getSwarmQueryKey({ path: { workspaceId } });
		let disposed = false;
		let generation = 0;
		const degraded = () => {
			generation++;
			setConnected(false);
			setFrames({});
		};
		let reading = false;
		let pending = false;
		let revision = 0;
		const previews = () => {
			if (reading) {
				pending = true;
				return;
			}
			const current = generation;
			const at = revision;
			reading = true;
			connection
				.invoke<SwarmUpdate[]>("ReadPreviews", workspaceId)
				.then((items) => {
					if (!disposed && generation === current && at === revision) {
						setFrames(
							Object.fromEntries(
								items
									.filter((item) => item.taskId && item.text && item.workspaceId === workspaceId)
									.map((item) => [item.taskId, item]),
							),
						);
					}
				})
				.catch(() => {
					if (!disposed && generation === current) {
						setFrames({});
					}
				})
				.finally(() => {
					reading = false;
					if (!disposed && pending) {
						pending = false;
						previews();
					}
				});
		};
		const update = (incoming: SwarmUpdate) => {
			if (disposed || incoming.workspaceId !== workspaceId) {
				return;
			}
			setVersion((current) => Math.max(current, incoming.version));
			if (!incoming.text && incoming.attemptId && incoming.fragment > 0) {
				previews();
				return;
			}
			if (!incoming.attemptId) {
				revision++;
				setFrames((all) => Object.fromEntries(Object.entries(all).filter(([, frame]) => frame.version >= incoming.version)));
			}
			const id = incoming.taskId;
			if (incoming.channel === "answer" && incoming.fragment > 0 && id && incoming.attemptId) {
				// Fragments are cumulative. A late snapshot for one task must not replace another task's preview.
				setFrames((all) => {
					const current = all[id];
					if (
						current &&
						incoming.version <= current.version &&
						(incoming.attemptId !== current.attemptId || incoming.fragment <= current.fragment)
					) {
						return all;
					}
					return { ...all, [id]: incoming };
				});
			}
		};
		const subscribe = async () => {
			if (connection.state !== HubConnectionState.Connected) {
				degraded();
				return;
			}
			const attempt = ++generation;
			try {
				const after = client.getQueryData<GetSwarmResponse>(queryKey)?.version ?? 0;
				const snapshot = await connection.invoke<Subscription>("SubscribeWorkspace", workspaceId, after);
				if (disposed || generation !== attempt || snapshot.workspaceId !== workspaceId) {
					return;
				}
				setVersion((current) => Math.max(current, snapshot.lastSequence));
				for (const item of snapshot.liveAttempts ?? (snapshot.live ? [snapshot.live] : [])) {
					update(item);
				}
				setConnected(true);
			} catch {
				if (!disposed && generation === attempt) {
					degraded();
				}
			}
		};
		hub.onReconnecting(degraded);
		hub.onClosed(degraded);
		connection.on("SwarmChanged", update);
		const leave = joinHubGroup(hub, ["UnsubscribeWorkspace", workspaceId], subscribe);
		return () => {
			disposed = true;
			connection.off("SwarmChanged", update);
			leave();
			hub.release();
		};
	}, [client, workspaceId]);

	return { connected, version, frames };
}
