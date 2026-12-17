import { z } from "zod";

import type { ListSwarmTemplatesResponse, SaveSwarmTemplateData } from "@/core/api/generated";

const budgetSchema = z
	.object({
		contextTokens: z.number().int().min(512).max(131072).nullish(),
		maxOutputTokens: z.number().int().min(1).max(131072).nullish(),
		timeoutSeconds: z.number().int().min(5).max(3600).nullish(),
	})
	.refine((value) => !value.contextTokens || !value.maxOutputTokens || value.maxOutputTokens < value.contextTokens);

const roleSchema = z.object({
	budget: budgetSchema.optional(),
	label: z.string().trim().min(1).max(60),
	objective: z.string().trim().min(1).max(1500),
	reasoningEffort: z.string().nullable(),
	readFrom: z.array(z.number().int().nonnegative()).max(4),
});

function connections({ participants }: { participants: z.infer<typeof roleSchema>[] }) {
	const labels = new Set(participants.map((member) => member.label.toLowerCase()));
	return (
		labels.size === participants.length &&
		participants.every(
			(member, index) =>
				member.readFrom.every((source) => source < index) && new Set(member.readFrom).size === member.readFrom.length,
		)
	);
}

export const rosterSchema = z
	.object({
		budget: budgetSchema.optional(),
		title: z.string().trim().min(1).max(100),
		assignment: z.string().trim().min(1).max(4000),
		model: z.string().min(1),
		participants: z
			.array(roleSchema.extend({ definitionId: z.uuid(), model: z.string().min(1).nullish() }))
			.min(1)
			.max(8),
	})
	.refine(connections);

const templateSchema = z
	.object({
		name: z.string().trim().min(1).max(100),
		budget: budgetSchema.optional(),
		participants: z
			.array(
				roleSchema.extend({
					definitionId: z.uuid().or(z.literal("")),
					definitionVersion: z.number().int().positive().optional(),
					needsDocuments: z.boolean().optional(),
					needsFacts: z.boolean().optional(),
				}),
			)
			.min(1)
			.max(8),
	})
	.refine(connections);

export type Member = z.infer<typeof rosterSchema>["participants"][number] & {
	key: string;
	definitionVersion?: number;
	needsDocuments?: boolean;
	needsFacts?: boolean;
};
export type Template = ListSwarmTemplatesResponse["templates"][number];

export function templateProjection(
	name: string,
	members: Member[],
	budget: Member["budget"],
	references: boolean,
): SaveSwarmTemplateData["body"]["setup"] | undefined {
	const parsed = templateSchema.safeParse({ name, budget, participants: members });
	if (
		!parsed.success ||
		(references && parsed.data.participants.some((member) => member.definitionId && !member.definitionVersion))
	) {
		return;
	}
	const { participants } = parsed.data;
	return {
		name: parsed.data.name,
		budget: parsed.data.budget,
		roles: participants.map((role) => ({
			label: role.label,
			objective: role.objective,
			reasoningEffort: role.reasoningEffort,
			budget: role.budget,
			readFrom: role.readFrom.map((index) => participants[index]?.label ?? ""),
			needsDocuments: role.needsDocuments,
			needsFacts: role.needsFacts,
			...(references && role.definitionId ? { definitionId: role.definitionId, definitionVersion: role.definitionVersion } : {}),
		})),
	};
}

export function templateMembers(entry: Template, definitions: { id: string; version?: number | null }[]): Member[] {
	const { roles } = entry.setup;
	return roles.map((role) => {
		const current = definitions.find((item) => item.id === role.definitionId && item.version === role.definitionVersion);
		return {
			key: crypto.randomUUID(),
			label: role.label,
			objective: role.objective,
			budget: role.budget ?? undefined,
			reasoningEffort: role.reasoningEffort ?? null,
			readFrom: (role.readFrom ?? []).map((label) => roles.findIndex((other) => other.label === label)),
			definitionId: current?.id ?? "",
			definitionVersion: current?.version ?? undefined,
			needsDocuments: role.needsDocuments ?? false,
			needsFacts: role.needsFacts ?? false,
		};
	});
}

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
