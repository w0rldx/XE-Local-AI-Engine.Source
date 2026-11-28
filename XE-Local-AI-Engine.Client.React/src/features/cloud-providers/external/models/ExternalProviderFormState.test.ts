import { describe, expect, it } from "vitest";

import { ApiError } from "@/core/api/errors/ApiError";
import type { ProblemDetails } from "@/core/api/models/ProblemDetails";
import {
	connectionToFormValues,
	createFormRowIds,
	type ExternalProviderConnectionDto,
	type ExternalProviderFormAction,
	type ExternalProviderFormState,
	emptyFormValues,
	emptyModelDraft,
	formReducer,
	initialFormState,
	parseConnectionsConflict,
	probeInputFingerprint,
	toProbeRequestBody,
	toSaveRequestBody,
} from "@/features/cloud-providers/external/models/ExternalProviderFormState";
import {
	type ExternalProviderCloudGrant,
	type ExternalProviderModelDraft,
	noCloudGrants,
} from "@/features/cloud-providers/external/models/ExternalProviderModel";

function storedConnection(overrides: Partial<ExternalProviderConnectionDto> = {}): ExternalProviderConnectionDto {
	return {
		id: "unsloth-box",
		displayName: "Unsloth box",
		baseUrl: "http://127.0.0.1:8080/v1",
		locality: "Local",
		cloudGrants: { ...noCloudGrants },
		hasApiKey: true,
		timeoutSeconds: 120,
		allowInsecureHttp: false,
		insecureTransport: false,
		models: [
			{
				wireId: "qwen3-27b",
				modelId: "ext:unsloth-box/qwen3-27b",
				displayName: "Qwen3 27B",
				contextLength: 32_768,
				supportsTools: true,
				supportsVision: false,
				supportsReasoning: true,
				supportsReasoningEffort: true,
				defaultReasoningEffort: "medium",
				apiSurface: "ChatCompletions",
				thinkingSwitch: null,
				thinkingBudget: null,
			},
		],
		...overrides,
	};
}

function stateWith(values: ExternalProviderFormState["values"]): ExternalProviderFormState {
	const rowIds = createFormRowIds(values);
	return { ...initialFormState, values, modelRowIds: rowIds.models };
}

// The editor always keeps at least one row, so a missing first row is a broken fixture rather than a case to handle.
function firstModel(values: ExternalProviderFormState["values"]): ExternalProviderModelDraft {
	const [model] = values.models;
	if (model === undefined) {
		throw new Error("expected at least one model row");
	}
	return model;
}

describe("connectionToFormValues", () => {
	it("loads a stored connection with the key blank and no pending removal", () => {
		const values = connectionToFormValues(storedConnection());

		expect(values.apiKey).toBe("");
		expect(values.clearApiKey).toBe(false);
		expect(values.connectionId).toBe("unsloth-box");
		expect(values.locality).toBe("Local");
		expect(values.timeoutSeconds).toBe("120");
	});

	it("loads the model rows with their declared capabilities and numeric fields as text", () => {
		const [model] = connectionToFormValues(storedConnection()).models;

		expect(model).toMatchObject({
			wireId: "qwen3-27b",
			displayName: "Qwen3 27B",
			contextLength: "32768",
			supportsTools: true,
			supportsReasoning: true,
			supportsReasoningEffort: true,
			defaultReasoningEffort: "medium",
		});
	});

	it("loads a model's declared API surface", () => {
		const [stored] = storedConnection().models ?? [];
		if (stored === undefined) {
			throw new Error("expected a stored model");
		}
		const [model] = connectionToFormValues(storedConnection({ models: [{ ...stored, apiSurface: "Responses" }] })).models;

		expect(model?.apiSurface).toBe("Responses");
	});

	it("gives a connection with no registered models one blank row to type into", () => {
		expect(connectionToFormValues(storedConnection({ models: [] })).models).toHaveLength(1);
	});
});

describe("toSaveRequestBody — API key contract", () => {
	it("omits apiKey entirely when the field is untouched, which preserves the stored key", () => {
		const body = toSaveRequestBody(connectionToFormValues(storedConnection()), "rev-1");

		expect("apiKey" in body).toBe(false);
		expect(body.clearApiKey).toBeUndefined();
	});

	it("omits apiKey for a whitespace-only field rather than sending a blank string", () => {
		const values = { ...connectionToFormValues(storedConnection()), apiKey: "   " };

		expect("apiKey" in toSaveRequestBody(values, "rev-1")).toBe(false);
	});

	it("sends the typed key verbatim when one was entered", () => {
		const values = { ...connectionToFormValues(storedConnection()), apiKey: "sk-unsloth-abc" };

		expect(toSaveRequestBody(values, "rev-1").apiKey).toBe("sk-unsloth-abc");
	});

	it("sends clearApiKey only after the explicit removal action", () => {
		const removed = formReducer(stateWith(connectionToFormValues(storedConnection())), { type: "removeApiKey" });
		const body = toSaveRequestBody(removed.values, "rev-1");

		expect(body.clearApiKey).toBe(true);
		expect("apiKey" in body).toBe(false);
	});

	it("carries the expected revision so a lost race is answered with a 409 rather than a silent overwrite", () => {
		expect(toSaveRequestBody(connectionToFormValues(storedConnection()), "rev-7").expectedRevision).toBe("rev-7");
	});
});

describe("cloud grants", () => {
	const grants: readonly ExternalProviderCloudGrant[] = ["localData", "unattendedRuns", "webTools", "mcpTools", "subAgents"];
	const cloud = (): ExternalProviderFormState => stateWith(connectionToFormValues(storedConnection({ locality: "Cloud" })));

	it("loads the stored grants into the editor", () => {
		const values = connectionToFormValues(
			storedConnection({ locality: "Cloud", cloudGrants: { ...noCloudGrants, webTools: true, subAgents: true } }),
		);

		expect(values.cloudGrants).toEqual({ ...noCloudGrants, webTools: true, subAgents: true });
	});

	it.each(grants)("round-trips the %s switch into a Cloud save request, and back off again", (grant) => {
		const on = formReducer(cloud(), { type: "setCloudGrant", grant, value: true });
		expect(toSaveRequestBody(on.values, "rev-1").cloudGrants).toEqual({ ...noCloudGrants, [grant]: true });

		const off = formReducer(on, { type: "setCloudGrant", grant, value: false });
		expect(toSaveRequestBody(off.values, "rev-1").cloudGrants).toEqual(noCloudGrants);
	});

	it("sends no grants once Trust is switched to Local, whatever the switches held", () => {
		const granted = formReducer(cloud(), { type: "setCloudGrant", grant: "mcpTools", value: true });
		const local = formReducer(granted, { type: "setLocality", value: "Local" });

		expect("cloudGrants" in toSaveRequestBody(local.values, "rev-1")).toBe(false);
	});

	it("keeps a probe result, because a grant is not part of what the probe tested", () => {
		const state = cloud();
		const probed = formReducer(state, {
			type: "probeSucceeded",
			fingerprint: probeInputFingerprint(state.values),
			result: { reachable: true, models: [] },
		});

		expect(formReducer(probed, { type: "setCloudGrant", grant: "webTools", value: true }).probe).not.toBeNull();
	});
});

describe("toSaveRequestBody — model rows", () => {
	it("drops rows with no backing model id", () => {
		const loaded = connectionToFormValues(storedConnection());
		const values = { ...loaded, models: [...loaded.models, emptyModelDraft] };

		expect(toSaveRequestBody(values, "rev-1").models.map((model) => model.wireId)).toEqual(["qwen3-27b"]);
	});

	it("drops the default effort when the model does not declare effort support", () => {
		const loaded = connectionToFormValues(storedConnection());
		const withoutEffort = { ...loaded, models: [{ ...firstModel(loaded), supportsReasoningEffort: false }] };
		const [model] = toSaveRequestBody(withoutEffort, "rev-1").models;

		expect(model?.supportsReasoningEffort).toBe(false);
		expect(model?.defaultReasoningEffort).toBeUndefined();
	});

	it("drops both the effort support flag and its default when reasoning itself is unchecked", () => {
		const loaded = connectionToFormValues(storedConnection());
		const withoutReasoning = { ...loaded, models: [{ ...firstModel(loaded), supportsReasoning: false }] };
		const [model] = toSaveRequestBody(withoutReasoning, "rev-1").models;

		expect(model?.supportsReasoning).toBe(false);
		expect(model?.supportsReasoningEffort).toBe(false);
		expect(model?.defaultReasoningEffort).toBeUndefined();
	});

	it("sends an Unknown answer as an explicit null rather than omitting it", () => {
		const loaded = connectionToFormValues(storedConnection());
		const unknown = { ...loaded, models: [{ ...firstModel(loaded), supportsTools: null, supportsVision: null }] };
		const [model] = toSaveRequestBody(unknown, "rev-1").models;

		expect(model).toHaveProperty("supportsTools", null);
		expect(model).toHaveProperty("supportsVision", null);
		expect(model?.supportsReasoning).toBe(true);
	});

	it("loads a stored Unknown answer as Unknown, not as No", () => {
		const connection = storedConnection();
		const [stored] = connection.models ?? [];
		const [model] = connectionToFormValues({
			...connection,
			models: stored ? [{ ...stored, supportsTools: null, supportsReasoning: null }] : [],
		}).models;

		expect(model).toMatchObject({ supportsTools: null, supportsReasoning: null, supportsReasoningEffort: null });
	});

	it("loads the stored insecure-HTTP opt-in and sends it only when it is on", () => {
		const optedIn = connectionToFormValues(
			storedConnection({ baseUrl: "http://192.168.1.40:8080/v1/", allowInsecureHttp: true }),
		);

		expect(optedIn.allowInsecureHttp).toBe(true);
		expect(toSaveRequestBody(optedIn, "rev-1").allowInsecureHttp).toBe(true);
		expect("allowInsecureHttp" in toSaveRequestBody(connectionToFormValues(storedConnection()), "rev-1")).toBe(false);
	});

	it("sends a blank optional display name, context length and timeout as undefined", () => {
		const loaded = connectionToFormValues(storedConnection());
		const blanked = {
			...loaded,
			timeoutSeconds: "",
			models: [{ ...firstModel(loaded), displayName: "", contextLength: "" }],
		};
		const body = toSaveRequestBody(blanked, "rev-1");

		expect(body.timeoutSeconds).toBeUndefined();
		expect(body.models[0]?.displayName).toBeUndefined();
		expect(body.models[0]?.contextLength).toBeUndefined();
	});
});

describe("parseConnectionsConflict", () => {
	function conflict(body: unknown): ApiError {
		return new ApiError(409, body as ProblemDetails);
	}

	it("recovers the stored configuration a 409 carries", () => {
		const parsed = parseConnectionsConflict(conflict({ revision: "rev-9", connections: [storedConnection()] }));

		expect(parsed?.revision).toBe("rev-9");
		expect(parsed?.connections).toHaveLength(1);
	});

	it("treats a 409 without connections as an empty configuration rather than a parse failure", () => {
		expect(parseConnectionsConflict(conflict({ revision: "rev-9" }))?.connections).toEqual([]);
	});

	it("returns null for a 409 that is not a connections response, so it reports as an ordinary error", () => {
		expect(parseConnectionsConflict(conflict({ title: "Conflict", detail: "something else" }))).toBeNull();
	});

	it("returns null for any other status and for a non-API error", () => {
		expect(parseConnectionsConflict(new ApiError(400, { revision: "rev-9" } as unknown as ProblemDetails))).toBeNull();
		expect(parseConnectionsConflict(new Error("boom"))).toBeNull();
	});
});

describe("formReducer", () => {
	it("clears the typed key when removal is requested — the request can only carry one instruction", () => {
		const typed = formReducer(initialFormState, { type: "setField", field: "apiKey", value: "sk-abc" });
		const removed = formReducer(typed, { type: "removeApiKey" });

		expect(removed.values.apiKey).toBe("");
		expect(removed.values.clearApiKey).toBe(true);
	});

	it("drops a probe result when the insecure-HTTP opt-in changes, since the probe's outcome depends on it", () => {
		const values = { ...emptyFormValues, baseUrl: "http://192.168.1.40:8080/v1" };
		const probed = formReducer(
			{ ...initialFormState, values },
			{ type: "probeSucceeded", fingerprint: probeInputFingerprint(values), result: { reachable: true, models: [] } },
		);
		expect(probed.probe).not.toBeNull();

		const toggled = formReducer(probed, { type: "setAllowInsecureHttp", value: true });

		expect(toggled.values.allowInsecureHttp).toBe(true);
		expect(toggled.probe).toBeNull();
	});

	it("lets the operator take back a removal", () => {
		const removed = formReducer(initialFormState, { type: "removeApiKey" });

		expect(formReducer(removed, { type: "keepApiKey" }).values.clearApiKey).toBe(false);
	});

	it("keeps one model row when the last one is removed", () => {
		const state = formReducer(initialFormState, { type: "removeModel", index: 0, replacementRowId: "row-x" });

		expect(state.values.models).toHaveLength(1);
		expect(state.modelRowIds).toEqual(["row-x"]);
	});

	it("fills the blank row when a probed model is picked, pre-filling the reported context length", () => {
		const state = formReducer(initialFormState, {
			type: "addProbedModel",
			wireId: "qwen3-27b",
			contextLength: 32_768,
			rowId: "row-1",
		});

		expect(state.values.models).toHaveLength(1);
		expect(state.values.models[0]).toMatchObject({ wireId: "qwen3-27b", contextLength: "32768" });
	});

	it("appends a probed model when every row is already filled", () => {
		const first = formReducer(initialFormState, { type: "addProbedModel", wireId: "a", contextLength: null, rowId: "row-1" });
		const second = formReducer(first, { type: "addProbedModel", wireId: "b", contextLength: null, rowId: "row-2" });

		expect(second.values.models.map((model) => model.wireId)).toEqual(["a", "b"]);
		expect(second.modelRowIds).toHaveLength(2);
	});

	it("ignores a probed model that is already registered", () => {
		const first = formReducer(initialFormState, { type: "addProbedModel", wireId: "a", contextLength: null, rowId: "row-1" });
		const again = formReducer(first, { type: "addProbedModel", wireId: " a ", contextLength: null, rowId: "row-2" });

		expect(again).toBe(first);
	});

	it("adds a probed model differing only in case — the store's wire-id identity is Ordinal, so both are real ids", () => {
		const first = formReducer(initialFormState, { type: "addProbedModel", wireId: "Foo", contextLength: null, rowId: "row-1" });
		const both = formReducer(first, { type: "addProbedModel", wireId: "foo", contextLength: null, rowId: "row-2" });

		expect(both.values.models.map((model) => model.wireId)).toEqual(["Foo", "foo"]);
	});

	it("leaves the context length blank when the probe reported none", () => {
		const state = formReducer(initialFormState, {
			type: "addProbedModel",
			wireId: "qwen3-27b",
			contextLength: undefined,
			rowId: "row-1",
		});

		expect(state.values.models[0]?.contextLength).toBe("");
	});

	it("sets one model's capability answer without touching its neighbours, which start Unknown", () => {
		const added = formReducer(initialFormState, { type: "addModel", rowId: "row-2" });
		const answered = formReducer(added, { type: "setModelFlag", index: 1, flag: "supportsTools", value: true });

		expect(answered.values.models[0]?.supportsTools).toBeNull();
		expect(answered.values.models[1]?.supportsTools).toBe(true);
	});

	it("clears the touched and submitted flags on reset", () => {
		const dirty = formReducer(formReducer(initialFormState, { type: "submit" }), {
			type: "touchField",
			field: "baseUrl",
		});
		const reset = formReducer(dirty, { type: "reset", values: emptyFormValues, rowIds: { models: ["row-1"] } });

		expect(reset.submitted).toBe(false);
		expect(reset.touched).toEqual({});
	});
});

describe("formReducer — API surface", () => {
	it("starts a new model row on Chat Completions", () => {
		expect(emptyModelDraft.apiSurface).toBe("ChatCompletions");
		const [model] = toSaveRequestBody({ ...emptyFormValues, models: [{ ...emptyModelDraft, wireId: "m" }] }, undefined).models;

		expect(model?.apiSurface).toBe("ChatCompletions");
	});

	it("sends the chosen surface in the save payload", () => {
		const state = stateWith(connectionToFormValues(storedConnection()));
		const changed = formReducer(state, { type: "setModelApiSurface", index: 0, value: "Responses" });
		const [model] = toSaveRequestBody(changed.values, "rev-1").models;

		expect(model?.apiSurface).toBe("Responses");
	});
});

describe("formReducer — contradictory reasoning declarations", () => {
	function reasoningModel(): ExternalProviderFormState {
		return stateWith(connectionToFormValues(storedConnection()));
	}

	it("clears the effort support flag and the default effort when reasoning is unchecked", () => {
		const off = formReducer(reasoningModel(), { type: "setModelFlag", index: 0, flag: "supportsReasoning", value: false });

		expect(off.values.models[0]).toMatchObject({
			supportsReasoning: false,
			supportsReasoningEffort: false,
			defaultReasoningEffort: "",
		});
	});

	it("clears only the default effort when effort support alone is unchecked", () => {
		const off = formReducer(reasoningModel(), { type: "setModelFlag", index: 0, flag: "supportsReasoningEffort", value: false });

		expect(off.values.models[0]).toMatchObject({
			supportsReasoning: true,
			supportsReasoningEffort: false,
			defaultReasoningEffort: "",
		});
	});

	it("does not restore a cleared effort when reasoning is switched back on", () => {
		const off = formReducer(reasoningModel(), { type: "setModelFlag", index: 0, flag: "supportsReasoning", value: false });
		const on = formReducer(off, { type: "setModelFlag", index: 0, flag: "supportsReasoning", value: true });

		expect(on.values.models[0]).toMatchObject({ supportsReasoningEffort: false, defaultReasoningEffort: "" });
	});

	it("canonicalizes a stored record that already carries the contradiction", () => {
		const contradictory = connectionToFormValues(
			storedConnection({
				models: [
					{
						wireId: "qwen3-27b",
						modelId: "ext:unsloth-box/qwen3-27b",
						displayName: null,
						contextLength: null,
						supportsTools: false,
						supportsVision: false,
						supportsReasoning: false,
						supportsReasoningEffort: true,
						defaultReasoningEffort: "high",
						apiSurface: "ChatCompletions",
						thinkingSwitch: true,
						thinkingBudget: true,
					},
				],
			}),
		);

		expect(contradictory.models[0]).toMatchObject({
			supportsReasoningEffort: false,
			defaultReasoningEffort: "",
			thinkingSwitch: false,
			thinkingBudget: false,
		});
	});

	it("makes the effort answer Unknown too when reasoning becomes Unknown", () => {
		const unknown = formReducer(reasoningModel(), { type: "setModelFlag", index: 0, flag: "supportsReasoning", value: null });

		expect(unknown.values.models[0]).toMatchObject({
			supportsReasoning: null,
			supportsReasoningEffort: null,
			defaultReasoningEffort: "",
		});
	});

	it("never lets an effort field reach the save payload with reasoning off", () => {
		const off = formReducer(reasoningModel(), { type: "setModelFlag", index: 0, flag: "supportsReasoning", value: false });
		const [model] = toSaveRequestBody(off.values, "rev-1").models;

		expect(model?.supportsReasoning).toBe(false);
		expect(model?.supportsReasoningEffort).toBe(false);
		expect(model?.defaultReasoningEffort).toBeUndefined();
	});
});

describe("thinking switch, thinking budget and default sampling", () => {
	function thinkingConnection(): ExternalProviderConnectionDto {
		const connection = storedConnection();
		const [stored] = connection.models ?? [];
		if (stored === undefined) {
			throw new Error("expected a stored model");
		}
		return {
			...connection,
			models: [
				{
					...stored,
					thinkingSwitch: true,
					thinkingBudget: true,
					sampling: { temperature: 0.7, topP: 0.95, topK: 20, presencePenalty: 1.5 },
				},
			],
		};
	}

	function thinkingState(): ExternalProviderFormState {
		return stateWith(connectionToFormValues(thinkingConnection()));
	}

	it("loads the stored answers and sampling, with the numbers as text", () => {
		expect(firstModel(thinkingState().values)).toMatchObject({
			thinkingSwitch: true,
			thinkingBudget: true,
			temperature: "0.7",
			topP: "0.95",
			topK: "20",
			presencePenalty: "1.5",
		});
	});

	it("round-trips edited tri-states and sampling through the save body and back", () => {
		const edited = [
			{ type: "setModelFlag", index: 0, flag: "thinkingBudget", value: null },
			{ type: "setModelField", index: 0, field: "temperature", value: "1.1" },
			{ type: "setModelField", index: 0, field: "topK", value: "" },
		] satisfies ExternalProviderFormAction[];
		const state = edited.reduce(formReducer, thinkingState());
		const [saved] = toSaveRequestBody(state.values, "rev-1").models;
		if (saved === undefined) {
			throw new Error("expected a saved model");
		}

		expect(saved).toMatchObject({
			thinkingSwitch: true,
			thinkingBudget: null,
			sampling: { temperature: 1.1, topP: 0.95, topK: undefined, presencePenalty: 1.5 },
		});

		// The server echoes the saved row (JSON drops the unset topK); loaded back, it is the edited row again.
		const echoed = JSON.parse(JSON.stringify(saved)) as typeof saved;
		const [stored] = thinkingConnection().models ?? [];
		const reloaded = connectionToFormValues({
			...thinkingConnection(),
			models: stored
				? [
						{
							...stored,
							thinkingSwitch: echoed.thinkingSwitch ?? null,
							thinkingBudget: echoed.thinkingBudget ?? null,
							sampling: echoed.sampling,
						},
					]
				: [],
		});
		expect(reloaded.models).toEqual(state.values.models);
	});

	it("sends a decimal comma as a plain number", () => {
		const edited = [
			{ type: "setModelField", index: 0, field: "temperature", value: "0,7" },
			{ type: "setModelField", index: 0, field: "topP", value: " 0,95 " },
			{ type: "setModelField", index: 0, field: "presencePenalty", value: "-1,5" },
		] satisfies ExternalProviderFormAction[];
		const [saved] = toSaveRequestBody(edited.reduce(formReducer, thinkingState()).values, "rev-1").models;

		expect(saved?.sampling).toMatchObject({ temperature: 0.7, topP: 0.95, presencePenalty: -1.5 });
	});

	it("sends no sampling object for a row with every sampling field blank", () => {
		const [model] = toSaveRequestBody(connectionToFormValues(storedConnection()), "rev-1").models;

		expect(model?.sampling).toBeUndefined();
		expect(model).toHaveProperty("thinkingSwitch", null);
		expect(model).toHaveProperty("thinkingBudget", null);
	});

	it("makes the switch and budget follow reasoning when it is no longer Yes, and keeps them off when it returns", () => {
		const off = formReducer(thinkingState(), { type: "setModelFlag", index: 0, flag: "supportsReasoning", value: false });
		expect(off.values.models[0]).toMatchObject({ thinkingSwitch: false, thinkingBudget: false });

		const unknown = formReducer(thinkingState(), { type: "setModelFlag", index: 0, flag: "supportsReasoning", value: null });
		expect(unknown.values.models[0]).toMatchObject({ thinkingSwitch: null, thinkingBudget: null });

		const on = formReducer(off, { type: "setModelFlag", index: 0, flag: "supportsReasoning", value: true });
		expect(on.values.models[0]).toMatchObject({ thinkingSwitch: false, thinkingBudget: false });
	});

	it("makes the budget follow the switch, and leaves the switch alone when only the budget changes", () => {
		const off = formReducer(thinkingState(), { type: "setModelFlag", index: 0, flag: "thinkingSwitch", value: false });
		expect(off.values.models[0]).toMatchObject({ supportsReasoning: true, thinkingSwitch: false, thinkingBudget: false });

		const budgetOff = formReducer(thinkingState(), { type: "setModelFlag", index: 0, flag: "thinkingBudget", value: false });
		expect(budgetOff.values.models[0]).toMatchObject({ thinkingSwitch: true, thinkingBudget: false });
	});

	it("never sends a switch or budget Yes the store would refuse, even from raw values", () => {
		const loaded = connectionToFormValues(thinkingConnection());
		const noReasoning = { ...loaded, models: [{ ...firstModel(loaded), supportsReasoning: false }] };
		const noSwitch = { ...loaded, models: [{ ...firstModel(loaded), thinkingSwitch: null }] };

		expect(toSaveRequestBody(noReasoning, "rev-1").models[0]).toMatchObject({ thinkingSwitch: false, thinkingBudget: false });
		expect(toSaveRequestBody(noSwitch, "rev-1").models[0]).toMatchObject({ thinkingSwitch: null, thinkingBudget: null });
	});
});

describe("formReducer — probe results are bound to the configuration they describe", () => {
	const reachable = { reachable: true, models: [{ id: "llama-3.1-8b", contextLength: 8192 }] };

	function probed(state: ExternalProviderFormState): ExternalProviderFormState {
		return formReducer(state, {
			type: "probeSucceeded",
			fingerprint: probeInputFingerprint(state.values),
			result: reachable,
		});
	}

	function stored(): ExternalProviderFormState {
		return stateWith(connectionToFormValues(storedConnection()));
	}

	it("keeps a result whose inputs are still on screen", () => {
		expect(probed(stored()).probe?.result).toEqual(reachable);
	});

	it("drops the result when the base URL changes — those models were discovered somewhere else", () => {
		const moved = formReducer(probed(stored()), { type: "setField", field: "baseUrl", value: "https://other.example.com/v1" });

		expect(moved.probe).toBeNull();
	});

	it("drops the result when the API-key field changes, and when a removal is requested", () => {
		expect(formReducer(probed(stored()), { type: "setField", field: "apiKey", value: "sk-new" }).probe).toBeNull();
		expect(formReducer(probed(stored()), { type: "removeApiKey" }).probe).toBeNull();
	});

	it("drops the result when another connection is loaded into the editor", () => {
		const other = connectionToFormValues(storedConnection({ id: "gateway", baseUrl: "https://gw.example.com/v1" }));
		const switched = formReducer(probed(stored()), { type: "reset", values: other, rowIds: createFormRowIds(other) });

		expect(switched.probe).toBeNull();
	});

	it("discards a reply that lands after the operator has already edited the address", () => {
		const before = probeInputFingerprint(stored().values);
		const edited = formReducer(stored(), { type: "setField", field: "baseUrl", value: "https://other.example.com/v1" });
		const late = formReducer(edited, { type: "probeSucceeded", fingerprint: before, result: reachable });

		expect(late.probe).toBeNull();
	});

	it("clears a failure on the same terms as a result", () => {
		const failed = formReducer(stored(), {
			type: "probeFailed",
			fingerprint: probeInputFingerprint(stored().values),
			failure: "Connection refused",
		});

		expect(failed.probe?.failure).toBe("Connection refused");
		expect(formReducer(failed, { type: "setField", field: "baseUrl", value: "http://127.0.0.1:9090/v1" }).probe).toBeNull();
	});
});

describe("toProbeRequestBody", () => {
	it("probes without the connection id when no key is stored, or while the key is being removed", () => {
		const keyless = connectionToFormValues(storedConnection({ hasApiKey: false }));
		expect(toProbeRequestBody(keyless, true, false)).toEqual({ baseUrl: "http://127.0.0.1:8080/v1" });

		const removing = formReducer(stateWith(connectionToFormValues(storedConnection())), { type: "removeApiKey" }).values;
		expect(toProbeRequestBody(removing, true, true)).not.toHaveProperty("connectionId");
	});
});
