import type { XeLocalAiEngineClientEndpointsModelFitV1ModelCatalogTestedModelResponse } from "@/core/api/generated";
import type { GgufFitVerdict, GgufTestedModel } from "@/core/model-downloads/models/GgufModels";

// Maps optional generated wire fields into required domain values; validation remains at the API boundary.
// Only API-projected sanitized fields are exposed.

const ggufFitVerdicts: readonly string[] = ["Fits", "Tight", "WontFit", "Unknown"] satisfies GgufFitVerdict[];

// A verdict this client does not know (a newer backend) maps to Unknown, which renders no colored badge.
function toGgufFitVerdict(value: string | undefined): GgufFitVerdict {
	return ggufFitVerdicts.includes(value ?? "") ? (value as GgufFitVerdict) : "Unknown";
}

export function toGgufTestedModel(dto: XeLocalAiEngineClientEndpointsModelFitV1ModelCatalogTestedModelResponse): GgufTestedModel {
	return {
		id: dto.id,
		displayName: dto.displayName,
		ggufRepo: dto.ggufRepo,
		license: dto.license,
		totalParamsB: dto.totalParamsB,
		notes: dto.notes ?? null,
		testedQuant: dto.testedQuant,
		testedSizeBytes: dto.testedSizeBytes,
		fitVerdict: toGgufFitVerdict(dto.fitVerdict),
	};
}
