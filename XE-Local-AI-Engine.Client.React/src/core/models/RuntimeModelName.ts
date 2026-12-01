// The `rt:{runtimeId}/` scheme of a model the node runs itself. It routes the request; the operator's name for the
// model is the artifact key after it, so no display shows the scheme. Shared by every feature that names a node-run
// model on screen (the chat picker and reply meta, the models page).
const RUNTIME_SCHEME = /^rt:([a-z0-9-]{1,32})\//;

/** A model id as the operator knows it: a node-run model's artifact key without its `rt:{runtimeId}/` scheme. */
export function withoutRuntimeScheme(id: string): string {
	return id.replace(RUNTIME_SCHEME, "");
}

/** The runtime id in a node-run model's `rt:{runtimeId}/` scheme; undefined for an id without one. */
export function runtimeIdOf(id: string): string | undefined {
	return RUNTIME_SCHEME.exec(id)?.[1];
}
