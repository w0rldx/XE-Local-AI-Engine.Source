import { z } from "zod";

export const rosterSchema = z
	.object({
		title: z.string().trim().min(1).max(100),
		assignment: z.string().trim().min(1).max(4000),
		model: z.string().min(1),
		participants: z
			.array(
				z.object({
					definitionId: z.uuid(),
					model: z.string().min(1).nullish(),
					label: z.string().trim().min(1).max(60),
					objective: z.string().trim().min(1).max(1500),
					reasoningEffort: z.string().nullable(),
					readFrom: z.array(z.number().int().nonnegative()).max(4),
				}),
			)
			.min(1)
			.max(8),
	})
	.refine(({ participants }) => {
		const labels = new Set(participants.map((member) => member.label.toLowerCase()));
		return (
			labels.size === participants.length &&
			participants.every(
				(member, index) =>
					member.readFrom.every((source) => source < index) && new Set(member.readFrom).size === member.readFrom.length,
			)
		);
	});

export type Member = z.infer<typeof rosterSchema>["participants"][number] & { key: string };

export function removeMember(members: Member[], position: number): Member[] {
	return members
		.filter((_, index) => index !== position)
		.map((member) => ({
			...member,
			readFrom: member.readFrom
				.filter((source) => source !== position)
				.map((source) => (source > position ? source - 1 : source)),
		}));
}
