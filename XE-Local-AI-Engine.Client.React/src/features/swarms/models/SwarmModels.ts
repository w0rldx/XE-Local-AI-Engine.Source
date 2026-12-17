import type { GetSwarmResponse, SendSwarmCommandData } from "@/core/api/generated";

export type SwarmState = GetSwarmResponse["state"];
export type SwarmTask = SwarmState["tasks"][number];
type SwarmCommand = SendSwarmCommandData["body"]["command"];
export type SwarmAction = Omit<SwarmCommand, "operationId" | "expectedVersion">;
export type SendCommand = (command: SwarmAction, onSuccess?: () => void) => void;

export function nextCommand(action: SwarmAction, version: number, retry?: SwarmCommand): SwarmCommand {
	if (retry) {
		// A lost receipt may have advanced the workspace. Reuse the whole request, including the old version.
		const { operationId: _id, expectedVersion: _version, ...previous } = retry;
		if (JSON.stringify(previous) === JSON.stringify(action)) {
			return retry;
		}
	}
	return { ...action, expectedVersion: version, operationId: crypto.randomUUID() };
}

export function labelOf(state: SwarmState, id: string | null) {
	return state.participants.find((participant) => participant.id === id)?.label;
}

export function audienceOptions(state: SwarmState) {
	const entries = state.participants
		.filter((member) => !member.retired && !member.parentId)
		.map((member) => ({ value: member.id, label: member.label }));
	const eligible = (ids: string[]) => ids.filter((id) => entries.some((entry) => entry.value === id));
	return { entries, eligible };
}

export function unfinished(task: SwarmTask) {
	return !task.result && task.status !== "Retired" && task.status !== "Withdrawn" && task.status !== "Cancelled";
}

export function canReceive(state: SwarmState, senderId: string, recipientId: string) {
	return state.grants.some((grant) => grant.senderId === senderId && grant.recipientId === recipientId && grant.enabled === true);
}

export type SwarmRoute = NonNullable<SwarmAction["route"]>;
export type SwarmCondition = NonNullable<SwarmAction["waitFor"]>;

export function allTasks(state: SwarmState) {
	return state.session?.recent?.length ? [...state.session.recent, ...state.tasks] : state.tasks;
}

export function deliveryAllowed(state: SwarmState, item: NonNullable<SwarmState["deliveries"]>[number], restricted: string[]) {
	const id = item.revisionId;
	const revision = id
		? (allTasks(state).find((task) => task.result?.id === id)?.result ??
			state.files?.find((file) => file.revision.id === id)?.revision)
		: undefined;
	return (
		!item.revoked &&
		(!item.senderId || canReceive(state, item.senderId, item.recipientId)) &&
		(!item.subscriptionId || state.subscriptions?.some((entry) => entry.id === item.subscriptionId && entry.enabled)) &&
		(!id || (revision && !revision.deleted && !restricted.includes(id)))
	);
}

export function keyed(kind: string) {
	return kind === "Blackboard" || kind === "Environment";
}

export function sharedVersion(state: SwarmState, kind: string, key: string | null | undefined) {
	return state.posts?.findLast((post) => post.kind === kind && post.key === key)?.version ?? 0;
}

export function routeValid(state: SwarmState, route: SwarmRoute, sender?: string) {
	return (
		route.recipients.length > 0 &&
		route.recipients.length <= (route.kind === "Delegate" ? 1 : 4) &&
		route.recipients.every(
			(id) =>
				(!sender || canReceive(state, sender, id)) &&
				(route.kind !== "Delegate" || !state.tasks.some((task) => task.participantId === id && unfinished(task))),
		) &&
		(!keyed(route.kind) ||
			(/^[a-zA-Z0-9._-]{1,48}$/.test(route.key ?? "") && route.expectedVersion === sharedVersion(state, route.kind, route.key)))
	);
}
