import { describe, expect, it } from "vitest";

import { toGgufTestedModel } from "@/core/model-downloads/models/GgufMappers";
import { type GgufFitVerdict, type GgufTestedModel, sortTestedModelsByFit } from "@/core/model-downloads/models/GgufModels";

describe("toGgufTestedModel", () => {
	it("maps a tested catalog model with its tested quant, size and fit, and coalesces an absent note to null", () => {
		const model = toGgufTestedModel({
			id: "granite-4.1-3b",
			displayName: "Granite 4.1 3B",
			publisher: "IBM",
			ggufRepo: "unsloth/granite-4.1-3b-GGUF",
			license: "apache-2.0",
			totalParamsB: 3.4,
			testedQuant: "Q4_K_M",
			testedSizeBytes: 2_099_502_400,
			fitVerdict: "Tight",
		});

		expect(model).toEqual({
			id: "granite-4.1-3b",
			displayName: "Granite 4.1 3B",
			ggufRepo: "unsloth/granite-4.1-3b-GGUF",
			license: "apache-2.0",
			totalParamsB: 3.4,
			notes: null,
			testedQuant: "Q4_K_M",
			testedSizeBytes: 2_099_502_400,
			fitVerdict: "Tight",
		});
	});

	it("maps a verdict this client does not know to Unknown", () => {
		const model = toGgufTestedModel({
			id: "granite-4.1-3b",
			displayName: "Granite 4.1 3B",
			publisher: "IBM",
			ggufRepo: "unsloth/granite-4.1-3b-GGUF",
			license: "apache-2.0",
			totalParamsB: 3.4,
			testedQuant: "Q4_K_M",
			testedSizeBytes: 2_099_502_400,
			fitVerdict: "Marginal",
		});

		expect(model.fitVerdict).toBe("Unknown");
	});
});

describe("sortTestedModelsByFit", () => {
	const tested = (id: string, totalParamsB: number, fitVerdict: GgufFitVerdict): GgufTestedModel => ({
		id,
		displayName: id,
		ggufRepo: `owner/${id}`,
		license: "apache-2.0",
		totalParamsB,
		notes: null,
		testedQuant: "Q4_K_M",
		testedSizeBytes: 1,
		fitVerdict,
	});
	const ids = (models: readonly GgufTestedModel[]): string[] => models.map((model) => model.id);

	it("lists Fits then Tight largest first, then WontFit smallest first", () => {
		const models = [
			tested("wont-big", 70, "WontFit"),
			tested("fits-small", 3, "Fits"),
			tested("tight-small", 8, "Tight"),
			tested("wont-small", 32, "WontFit"),
			tested("fits-big", 14, "Fits"),
			tested("tight-big", 27, "Tight"),
		];

		expect(ids(sortTestedModelsByFit(models))).toEqual([
			"fits-big",
			"fits-small",
			"tight-big",
			"tight-small",
			"wont-small",
			"wont-big",
		]);
	});

	it("keeps the given order while any verdict is Unknown", () => {
		const models = [tested("b", 3, "WontFit"), tested("a", 14, "Unknown"), tested("c", 8, "Fits")];

		expect(ids(sortTestedModelsByFit(models))).toEqual(["b", "a", "c"]);
	});

	it("breaks a size tie by id", () => {
		const models = [
			tested("qwen", 8, "Fits"),
			tested("granite", 8, "Fits"),
			tested("z", 8, "WontFit"),
			tested("y", 8, "WontFit"),
		];

		expect(ids(sortTestedModelsByFit(models))).toEqual(["granite", "qwen", "y", "z"]);
	});

	it("does not mutate its input", () => {
		const models = [tested("small", 3, "Fits"), tested("big", 14, "Fits")];

		sortTestedModelsByFit(models);

		expect(ids(models)).toEqual(["small", "big"]);
	});
});
