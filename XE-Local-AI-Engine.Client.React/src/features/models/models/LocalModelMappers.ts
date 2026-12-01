import type {
	XeLocalAiEngineClientEndpointsLocalModelsV1LocalModelResponse,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeModelResponse as RuntimeModel,
	XeLocalAiEngineClientEndpointsRuntimesV1RuntimeResponse as Runtime,
} from "@/core/api/generated";
import { EXTERNAL_PROVIDER, runtimeDisplayName } from "@/core/models/LocalModelProviders";
import { withoutRuntimeScheme } from "@/core/models/RuntimeModelName";
import {
	emptyModelValue,
	formatModelModifiedDate,
	formatModelSize,
	type InstalledModelRow,
	type InstalledRuntimeState,
	type LocalModelOrigin,
	type LocalModelViewModel,
} from "@/features/models/models/LocalModelModel";

type LocalModelWire = XeLocalAiEngineClientEndpointsLocalModelsV1LocalModelResponse;

function localModelOrigin(value: LocalModelWire["origin"]): LocalModelOrigin | null {
	if (value === "huggingface") {
		return "huggingface";
	}
	if (value === "imported") {
		return "imported";
	}
	return null;
}

// Maps optional generated wire fields into required domain values; validation remains at the API boundary.
// Only API-projected sanitized fields are exposed.

/**
 * True for the models this node runs on its own runtimes — everything the catalog lists except the operator-registered
 * external endpoints.
 *
 * The list endpoint appends external registrations so the chat picker can offer them, but they are not files in the
 * model store: there is nothing to delete, reset a kind override on, or count as installed, and they are
 * managed only from the External providers page. Every install/lifecycle surface reading this list filters through
 * here so a Delete or Reset action can never be offered against a remote endpoint.
 */
function isInstalledLocalModel(dto: LocalModelWire): boolean {
	return dto.provider !== EXTERNAL_PROVIDER;
}

// Projects a generated local-model item into the display view-model (formatted size/date labels, em-dash fallbacks).
function toLocalModelViewModel(dto: LocalModelWire): LocalModelViewModel {
	return {
		modelName: dto.modelName ?? "",
		displayName: dto.displayLabel?.trim() || withoutRuntimeScheme(dto.modelName ?? ""),
		runtimeId: dto.runtimeId ?? null,
		artifactKey: dto.artifactKey ?? dto.modelName ?? "",
		origin: localModelOrigin(dto.origin),
		sizeLabel: formatModelSize(dto.sizeBytes),
		modifiedDateLabel: formatModelModifiedDate(dto.modifiedAtUtc),
		familyLabel: dto.family?.trim() || emptyModelValue,
		parameterSizeLabel: dto.parameterSize?.trim() || emptyModelValue,
		quantizationLabel: dto.quantizationLevel?.trim() || emptyModelValue,
		isSelected: dto.isSelected ?? false,
		kind: dto.kind ?? "Unknown",
		detectedKind: dto.detectedKind ?? "Unknown",
		capabilities: dto.capabilities ?? [],
		isOverridden: dto.isOverridden ?? false,
	};
}

// A model the runtimes listing knows but the model list does not offer (downloading, unverified): only its runtime facts.
function runtimeOnlyViewModel(model: RuntimeModel): LocalModelViewModel {
	return {
		modelName: model.routingModelId,
		displayName: model.displayName.trim() || withoutRuntimeScheme(model.routingModelId),
		runtimeId: model.runtimeId,
		artifactKey: model.artifactKey,
		origin: null,
		sizeLabel: formatModelSize(model.totalBytes),
		modifiedDateLabel: emptyModelValue,
		familyLabel: emptyModelValue,
		parameterSizeLabel: emptyModelValue,
		quantizationLabel: emptyModelValue,
		isSelected: false,
		kind: "Unknown",
		detectedKind: "Unknown",
		capabilities: [],
		isOverridden: false,
	};
}

// Named before `GET runtimes/models` answers, so a first render never shows the raw runtime id.
function runtimeName(runtimeId: string | null, runtimes: readonly Runtime[]): string | null {
	return runtimeId === null
		? null
		: runtimeDisplayName(runtimeId, runtimes.find((candidate) => candidate.runtimeId === runtimeId)?.displayName);
}

function runtimeState(model: RuntimeModel, runtimes: readonly Runtime[]): InstalledRuntimeState {
	const runtime = runtimes.find((candidate) => candidate.runtimeId === model.runtimeId);
	return {
		state: model.state,
		tested: model.tested,
		verified: model.verification?.verified ?? false,
		verifying: model.verification?.running ?? false,
		verificationRequired: runtime?.verification === "RequiredBeforeOffer",
		verifiedAtUtc: model.verification?.verifiedAtUtc ?? null,
		budgetSupported: model.verification?.budgetSupported ?? false,
		downloadedBytes: model.downloadedBytes ?? null,
		totalBytes: model.totalBytes ?? null,
		lastFailure: model.verification?.lastFailure ?? model.lastFailure ?? null,
	};
}

/**
 * The one installed list over every runtime: the model list's entries in its order, each joined with its runtime row by
 * routing id, then the runtime models the list does not offer yet (downloading, awaiting verification).
 */
export function toInstalledModelRows(
	listed: readonly LocalModelWire[],
	runtimeModels: readonly RuntimeModel[],
	runtimes: readonly Runtime[],
): InstalledModelRow[] {
	const unlisted = new Map(runtimeModels.map((model) => [model.routingModelId, model]));
	const listedRows = listed.filter(isInstalledLocalModel).map((dto): InstalledModelRow => {
		const model = toLocalModelViewModel(dto);
		const runtimeModel = unlisted.get(model.modelName);
		unlisted.delete(model.modelName);
		return {
			...model,
			offered: true,
			runtime: runtimeModel ? runtimeState(runtimeModel, runtimes) : null,
			runtimeName: runtimeName(model.runtimeId, runtimes),
		};
	});
	const runtimeRows = [...unlisted.values()].map(
		(model): InstalledModelRow => ({
			...runtimeOnlyViewModel(model),
			offered: false,
			runtime: runtimeState(model, runtimes),
			runtimeName: runtimeName(model.runtimeId, runtimes),
		}),
	);
	return [...listedRows, ...runtimeRows];
}
