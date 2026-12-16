// @vitest-environment jsdom

import { cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import { afterEach, assert, expect, it, vi } from "vitest";

import type { CreateSwarmData } from "@/core/api/generated";
import { listAgentDefinitionsQueryKey, listLocalModelsQueryKey } from "@/core/api/generated/@tanstack/react-query.gen";
import { SwarmSetup } from "@/features/swarms/components/SwarmSetup";
import { chooseOption } from "@/test/ChooseOption";
import { createTestQueryClient, renderWithProviders } from "@/test/RenderWithProviders";

const submit = vi.hoisted(() => vi.fn<(options: Pick<CreateSwarmData, "body">) => Promise<{ workspaceId: string }>>());
vi.mock("@/core/api/generated/@tanstack/react-query.gen", async (load) => ({
	...(await load<typeof import("@/core/api/generated/@tanstack/react-query.gen")>()),
	createSwarmMutation: () => ({ mutationFn: submit }),
}));

afterEach(cleanup);

it("retains compatible agents, clears incompatible pins and retries the same creation after a lost response", async () => {
	const client = createTestQueryClient();
	client.setDefaultOptions({ queries: { staleTime: Number.POSITIVE_INFINITY, retry: false } });
	const shared = crypto.randomUUID();
	client.setQueryData(listAgentDefinitionsQueryKey(), {
		items: [
			{ id: shared, name: "Flexible", kind: "Single" },
			{ id: crypto.randomUUID(), name: "Pinned", modelProfile: "rt:llamacpp/first", kind: "Single" },
			{ id: crypto.randomUUID(), name: "Coordinator", kind: "Orchestrator" },
		],
	});
	client.setQueryData(listLocalModelsQueryKey(), {
		items: ["first", "second"].map((artifactKey) => ({
			modelName: `rt:llamacpp/${artifactKey}`,
			artifactKey,
			runtimeId: "llamacpp",
			kind: "Chat",
		})),
	});
	const onCreated = vi.fn();
	submit.mockRejectedValueOnce(new Error("Lost response")).mockResolvedValueOnce({ workspaceId: "workspace" });
	renderWithProviders(<SwarmSetup onCreated={onCreated} />, { queryClient: client });
	fireEvent.change(screen.getByLabelText(/^Workspace name/), { target: { value: "Library" } });
	fireEvent.change(screen.getByLabelText(/^Shared assignment/), { target: { value: "Write an invitation" } });
	await chooseOption(/^Local model/, "first");
	await chooseOption("Saved agent · Author", "Flexible");
	await chooseOption("Saved agent · Reviewer", "Pinned");
	await chooseOption("Saved agent · Editor", "Flexible");
	await chooseOption(/^Local model/, "second");
	const selection = (name: string) => screen.getByRole<HTMLInputElement>("combobox", { name: `Saved agent · ${name}` }).value;
	expect(selection("Author")).toBe("Flexible");
	expect(selection("Reviewer")).toBe("");
	expect(selection("Editor")).toBe("Flexible");
	await chooseOption("Saved agent · Reviewer", "Flexible");
	await chooseOption("Participant model · Editor", "first");
	const create = screen.getByRole("button", { name: "Create workspace" });
	fireEvent.click(create);
	await screen.findByText("Lost response");
	fireEvent.click(create);
	await waitFor(() => expect(onCreated).toHaveBeenCalledWith("workspace"));
	expect(submit).toHaveBeenCalledTimes(2);
	const first = submit.mock.calls[0]?.[0].body;
	assert.isDefined(first);
	expect(first.operationId).toBeTruthy();
	expect(first.model).toBe("rt:llamacpp/second");
	expect(first.participants.map((p) => p.model)).toEqual([undefined, undefined, "rt:llamacpp/first"]);
	expect(first.participants.map((p) => p.definitionId)).toEqual([shared, shared, shared]);
	expect(first.participants.map((p) => p.readFrom)).toEqual([[], [0], [0, 1]]);
	expect(submit.mock.calls[1]?.[0].body).toEqual(first);
});
