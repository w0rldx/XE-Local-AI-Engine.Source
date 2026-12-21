// Pure display view-models + formatting helpers for the models feature. The wire DTO types live in the generated
// hey-api SDK (the migrated page reads them directly); the mappers that coalesce the optional-field generated
// responses into these view-models live in LocalModelMappers.ts.

import type {
	XeLocalAiEngineProvidersAbstractionsContractsLocalModelOrigin,
	XeLocalAiEngineProvidersAbstractionsRuntimesRuntimeArtifactState,
} from "@/core/api/generated";
import { formatBytes } from "@/core/formatting/BytesFormatting";

export interface LocalModelViewModel {
	// The routing id (`rt:llamacpp/{artifactKey}`) every model route and the default selection take.
	modelName: string;
	// What the page shows for the model: its display label, else the routing id without its `rt:{runtimeId}/` scheme.
	displayName: string;
	// The runtime that serves this model (llama.cpp, Strata or vLLM), null for an entry no runtime of this node serves. Only
	// llama.cpp owns the original GGUF to inspect, so that tab is gated on this.
	runtimeId: string | null;
	// The runtime's own name for the model, which model-fit recommendations and the tested catalog are keyed by.
	artifactKey: string;
	origin: LocalModelOrigin | null;
	sizeLabel: string;
	modifiedDateLabel: string;
	familyLabel: string;
	parameterSizeLabel: string;
	quantizationLabel: string;
	isSelected: boolean;
	kind: string;
	detectedKind: string;
	capabilities: string[];
	isOverridden: boolean;
}

export type LocalModelOrigin = XeLocalAiEngineProvidersAbstractionsContractsLocalModelOrigin;

/** A model's state on the runtime that serves it, from the runtimes listing. */
export interface InstalledRuntimeState {
	readonly state: XeLocalAiEngineProvidersAbstractionsRuntimesRuntimeArtifactState;
	// The model is the catalog's tested configuration for this runtime.
	readonly tested: boolean;
	readonly verified: boolean;
	readonly verifying: boolean;
	// The runtime offers the model only once its load test passed on this node (vLLM or Strata); otherwise the badge is optional.
	readonly verificationRequired: boolean;
	// When the last verification passed, for the badge's tooltip.
	readonly verifiedAtUtc: string | null;
	// The verification found the thinking budget honoured (vLLM).
	readonly budgetSupported: boolean;
	// A running download's progress; null when the runtime does not report it.
	readonly downloadedBytes: number | null;
	readonly totalBytes: number | null;
	readonly lastFailure: string | null;
}

/** One row of the installed list: every runtime's models, joined with the model list's details where it has them. */
export interface InstalledModelRow extends LocalModelViewModel {
	// The serving runtime's name, from `GET runtimes` when it answered, else its known name; null for no runtime.
	readonly runtimeName: string | null;
	// Null when the runtimes listing has no row for the model (it failed, or has not answered yet).
	readonly runtime: InstalledRuntimeState | null;
	// The model list offers the model (chat, default, kind); a model still downloading or awaiting its verification is not.
	readonly offered: boolean;
}

export const emptyModelValue = "—";

export function formatModelSize(sizeBytes: number | null | undefined): string {
	if (sizeBytes === null || sizeBytes === undefined || !Number.isFinite(sizeBytes) || sizeBytes < 0) {
		return emptyModelValue;
	}
	return formatBytes(sizeBytes);
}

export function formatModelModifiedDate(modifiedAtUtc: number | null | undefined): string {
	if (modifiedAtUtc === null || modifiedAtUtc === undefined || !Number.isFinite(modifiedAtUtc)) {
		return emptyModelValue;
	}

	return new Date(modifiedAtUtc).toISOString().slice(0, 10);
}
