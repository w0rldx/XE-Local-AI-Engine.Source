import { HubConnectionState } from "@microsoft/signalr";
import { useEffect, useState } from "react";

import { acquireHubConnection } from "@/core/api/signalr/SharedHubConnection";

export function useSwarmSummary(workspaceId: string, attemptId: string) {
	const [view, setView] = useState<{ workspaceId: string; attemptId: string; text: string } | null>(null);
	const watching = view?.workspaceId === workspaceId && view.attemptId === attemptId;
	useEffect(() => {
		if (!watching) {
			return;
		}
		const hub = acquireHubConnection("swarms/hub");
		let live = true;
		let subscription: { dispose: () => void } | undefined;
		const stop = () => {
			if (live) {
				live = false;
				setView(null);
			}
		};
		hub.onReconnecting(stop);
		hub.onClosed(stop);
		hub.whenStarted
			.then(() => {
				if (!live || hub.connection.state !== HubConnectionState.Connected) {
					stop();
					return;
				}
				subscription = hub.connection.stream<string>("WatchSummary", workspaceId, attemptId).subscribe({
					next: (delta) => {
						if (live && delta) {
							setView((current) =>
								current && current.text.length + delta.length <= 16_384 ? { ...current, text: current.text + delta } : null,
							);
						}
					},
					complete: stop,
					error: stop,
				});
			})
			.catch(stop);
		return () => {
			live = false;
			subscription?.dispose();
			hub.release();
		};
	}, [workspaceId, attemptId, watching]);
	return {
		text: watching ? view.text : null,
		toggle: () => setView(watching ? null : { workspaceId, attemptId, text: "" }),
	};
}
