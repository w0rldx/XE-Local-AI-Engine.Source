import { describe, expect, it } from "vitest";

import {
	type Member,
	removeMember,
	rosterSchema,
	templateMembers,
	templateProjection,
} from "@/features/swarms/models/SwarmSetupModel";

function member(label: string, readFrom: number[]): Member {
	return {
		key: label,
		label,
		objective: "Produce text.",
		definitionId: "11111111-1111-4111-8111-111111111111",
		reasoningEffort: null,
		readFrom,
	};
}

const draft = {
	title: "Team",
	assignment: "Prepare a guide",
	model: "rt:llamacpp/example",
	participants: [member("First", []), member("Second", [0]), member("Third", [0, 1])],
};

describe("Swarm setup", () => {
	it("keeps local turn limits optional and rejects a reply that fills the context", () => {
		const budget = { contextTokens: 8192, maxOutputTokens: 128, timeoutSeconds: 30 };
		const configured = { ...draft, budget, participants: [{ ...member("Writer", []), budget: { maxOutputTokens: 4096 } }] };
		expect(rosterSchema.parse(configured)).toMatchObject({ budget, participants: [{ budget: { maxOutputTokens: 4096 } }] });
		expect(rosterSchema.safeParse({ ...draft, budget: { ...budget, maxOutputTokens: 8192 } }).success).toBe(false);
		expect(rosterSchema.safeParse({ ...draft, budget: { timeoutSeconds: 0 } }).success).toBe(false);
	});

	it("retains directed inputs after removing an earlier participant and sends no local keys", () => {
		const participants = removeMember(draft.participants, 0);
		expect(participants.map((entry) => entry.readFrom)).toEqual([[], [0]]);
		const parsed = rosterSchema.parse({ ...draft, participants });
		expect(parsed.participants[0]).not.toHaveProperty("key");
		expect(parsed.participants[0]?.definitionId).toBe(parsed.participants[1]?.definitionId);
	});
	it("rejects ambiguous labels, duplicate sources, forward references and excessive rosters", () => {
		for (const participants of [
			[member("One", []), member("one ", [])],
			[member("One", []), member("Two", [0, 0])],
			[member("One", [1]), member("Two", [])],
			Array.from({ length: 9 }, (_, i) => member(String(i), [])),
		]) {
			expect(rosterSchema.safeParse({ ...draft, participants }).success).toBe(false);
		}
	});
});

it("projects only reviewed roles, excludes model and resource identifiers and clears stale definitions", () => {
	const role = {
		...member("Specialist", []),
		definitionVersion: 5,
		model: "private-remote",
		needsDocuments: true,
		needsFacts: true,
		budget: { maxOutputTokens: 520 },
		grant: "hidden",
	};
	const editor = { ...member("Editor", [0]), definitionVersion: 5 };
	const setup = templateProjection("Review", [role, editor], { timeoutSeconds: 300 }, true);
	expect(setup?.roles[1]?.readFrom).toEqual(["Specialist"]);
	expect(JSON.stringify(setup)).not.toContain("private-remote");
	expect(JSON.stringify(setup)).not.toContain("hidden");
	expect(templateProjection("Review", [role], undefined, false)?.roles[0]?.definitionId).toBeUndefined();
	expect(templateProjection("Review", [role, role], undefined, true)).toBeUndefined();
	if (!setup) {
		throw new Error("Missing role setup");
	}
	const saved = { id: crypto.randomUUID(), version: "1", updatedAtUtc: 10, setup };
	const roster = templateMembers(saved, [{ id: role.definitionId, version: 6 }]);
	expect(roster[1]?.readFrom).toEqual([0]);
	expect(roster[0]?.definitionId).toBe("");
	expect(roster[0]?.key).not.toBe(role.key);
	expect(roster[0]?.model).toBeUndefined();
	expect(roster[0]?.needsDocuments).toBe(true);
	expect(roster[0]?.budget?.maxOutputTokens).toBe(520);
});
