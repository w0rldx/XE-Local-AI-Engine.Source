// Domain models for GGUF acquisition; GgufMappers normalizes optional generated wire fields.

// Domain view-model for one curated-catalog model the authors ran through their live scenario checks, offered on the
// models page. fitVerdict grades testedQuant only.
export interface GgufTestedModel {
	readonly id: string;
	readonly displayName: string;
	readonly ggufRepo: string;
	readonly license: string;
	readonly totalParamsB: number;
	readonly notes: string | null;
	readonly testedQuant: string;
	readonly testedSizeBytes: number;
	readonly fitVerdict: GgufFitVerdict;
}

// Per-file hardware fit verdict the backend derives from file size vs free VRAM: Fits (size + margin ≤ free),
// Tight (fits but margin eats in), WontFit (size > free), Unknown (VRAM probe unavailable, e.g. no GPU / WSL).
export type GgufFitVerdict = "Fits" | "Tight" | "WontFit" | "Unknown";

const testedFitGroupRank: Record<GgufFitVerdict, number> = { Fits: 0, Tight: 1, WontFit: 2, Unknown: 3 };

// Best fitting first: Fits then Tight, each largest model first, then WontFit smallest first; ties by id (ordinal). While
// any verdict is Unknown the server order is kept, so a first landing reorders once, when the verdicts arrive.
export function sortTestedModelsByFit(models: readonly GgufTestedModel[]): readonly GgufTestedModel[] {
	if (models.some((model) => model.fitVerdict === "Unknown")) {
		return models;
	}
	return [...models].sort((a, b) => {
		const group = testedFitGroupRank[a.fitVerdict] - testedFitGroupRank[b.fitVerdict];
		if (group !== 0) {
			return group;
		}
		const size = a.fitVerdict === "WontFit" ? a.totalParamsB - b.totalParamsB : b.totalParamsB - a.totalParamsB;
		if (size !== 0) {
			return size;
		}
		return a.id < b.id ? -1 : a.id > b.id ? 1 : 0;
	});
}
