// @vitest-environment jsdom

import { cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import { afterEach, assert, expect, it, vi } from "vitest";

import type { CreateSwarmData } from "@/core/api/generated";
import {
	listAgentDefinitionsQueryKey,
	listLocalModelsQueryKey,
	listSwarmTemplatesQueryKey,
} from "@/core/api/generated/@tanstack/react-query.gen";
import { ConfirmContext } from "@/core/ui/context/ConfirmContext";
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
	renderWithProviders(
		<ConfirmContext.Provider value={{ confirm: vi.fn() }}>
			<SwarmSetup onCreated={onCreated} />
		</ConfirmContext.Provider>,
		{ queryClient: client },
	);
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

it("opens templates without starting work, requires a fresh assignment, local model and reviewed roster", async () => {
	submit.mockReset();
	const client = createTestQueryClient();
	client.setDefaultOptions({ queries: { staleTime: Number.POSITIVE_INFINITY, retry: false } });
	const id = crypto.randomUUID();
	const definition = crypto.randomUUID();
	client.setQueryData(listAgentDefinitionsQueryKey(), {
		items: [{ id: definition, name: "Reader", kind: "Single", version: 2 }],
	});
	client.setQueryData(listLocalModelsQueryKey(), {
		items: [{ modelName: "rt:llamacpp/first", artifactKey: "first", runtimeId: "llamacpp", kind: "Chat" }],
	});
	client.setQueryData(listSwarmTemplatesQueryKey({ query: { offset: 0 } }), {
		templates: [
			{
				id,
				version: "7",
				updatedAtUtc: 10,
				setup: {
					name: "Specialists",
					roles: [
						{ label: "Analyst", objective: "Find dates", definitionId: definition, definitionVersion: 1, needsDocuments: true },
					],
				},
			},
		],
	});
	const confirm = vi.fn().mockResolvedValueOnce(true).mockResolvedValueOnce(false).mockResolvedValueOnce(true);
	renderWithProviders(
		<ConfirmContext.Provider value={{ confirm }}>
			<SwarmSetup onCreated={vi.fn()} />
		</ConfirmContext.Provider>,
		{ queryClient: client },
	);
	fireEvent.change(screen.getByLabelText(/^Workspace name/), { target: { value: "Private" } });
	fireEvent.change(screen.getByLabelText(/^Shared assignment/), { target: { value: "Sensitive assignment" } });
	await chooseOption(/^Local model/, "first");
	fireEvent.click(screen.getByRole("button", { name: "Setup templates" }));
	await chooseOption("Saved template", `Specialists · v7 · ${id.slice(0, 8)}`);
	fireEvent.click(screen.getByRole("button", { name: "Open template" }));
	await screen.findByText(/Some saved agents have changed/);
	expect(screen.getByLabelText<HTMLInputElement>(/^Workspace name/).value).toBe("");
	expect(screen.getByLabelText<HTMLInputElement>(/^Shared assignment/).value).toBe("");
	expect(screen.getByRole<HTMLInputElement>("combobox", { name: /^Local model/ }).value).toBe("");
	expect(submit).not.toHaveBeenCalled();
	fireEvent.change(screen.getByLabelText(/^Workspace name/), { target: { value: "Today" } });
	fireEvent.change(screen.getByLabelText(/^Shared assignment/), { target: { value: "Fresh assignment" } });
	await chooseOption(/^Local model/, "first");
	await chooseOption("Saved agent · Analyst", "Reader");
	const create = screen.getByRole("button", { name: "Create workspace" });
	fireEvent.click(create);
	await waitFor(() => expect(confirm).toHaveBeenCalledTimes(2));
	expect(submit).not.toHaveBeenCalled();
	submit.mockResolvedValueOnce({ workspaceId: "created" });
	fireEvent.click(create);
	await waitFor(() => expect(submit).toHaveBeenCalledTimes(1));
	expect(submit.mock.calls[0]?.[0].body).toMatchObject({
		template: { id, version: "7", rosterConfirmed: true },
		continueRounds: true,
		assignment: "Fresh assignment",
		participants: [{ label: "Analyst", definitionId: definition, definitionVersion: 2 }],
	});
});
