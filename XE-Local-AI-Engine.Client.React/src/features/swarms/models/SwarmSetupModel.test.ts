import { describe, expect, it } from "vitest";

import { type Member, removeMember, rosterSchema } from "@/features/swarms/models/SwarmSetupModel";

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
