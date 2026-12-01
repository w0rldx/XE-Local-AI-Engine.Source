// @vitest-environment jsdom

import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { HttpResponse, http } from "msw";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { XeLocalAiEngineClientEndpointsRuntimesV1RuntimeModelOptionsResponse as RuntimeModelOptions } from "@/core/api/generated";
import { listLocalModelsQueryKey, listRuntimeModelsQueryKey } from "@/core/api/generated/@tanstack/react-query.gen";
import { LaunchOptionsPanel } from "@/features/models/components/LaunchOptionsPanel";
import { domainErrorRoute, jsonRoute, localApiPath } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { createTestQueryClient, renderWithProviders } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

// The form is rendered from the runtime's schema, sends the whole set, and shows what the node says about it.

setupMswServer();

const modelId = "rt:vllm/custom-org-m-0123abcd";

function options(overrides: Partial<RuntimeModelOptions> = {}): RuntimeModelOptions {
	return {
		modelId,
		fields: [
			{ key: "max-model-len", kind: "WholeNumber", nullable: false, minimum: 512, maximum: 32768, choices: [] },
			{ key: "gpu-memory-gib", kind: "DecimalNumber", nullable: true, choices: [] },
			{ key: "tool-parser", kind: "Enum", nullable: true, choices: ["hermes", "qwen3_coder"] },
			{ key: "capabilities", kind: "EnumSet", nullable: false, choices: ["Tools", "Vision"] },
		],
		values: {
			"max-model-len": { wholeNumber: 16384 },
			"tool-parser": { choice: "hermes" },
			capabilities: { choices: ["Tools"] },
		},
		editable: true,
		notices: [{ message: "Custom llama-server arguments were replaced by typed options in this version." }],
		warnings: [],
		...overrides,
	};
}

describe("LaunchOptionsPanel", () => {
	afterEach(() => {
		server.events.removeAllListeners();
	});

	it("renders each option from the schema with its stored value and the node's notice", async () => {
		server.use(jsonRoute("get", "runtimes/models/options", options()));
		renderWithProviders(<LaunchOptionsPanel modelId={modelId} />);

		const form = await screen.findByTestId("launch-options-form");
		expect((within(form).getByRole("textbox", { name: "Context length (tokens)" }) as HTMLInputElement).value).toBe("16384");
		expect((within(form).getByRole("textbox", { name: "GPU memory (GiB)" }) as HTMLInputElement).placeholder).toBe("Automatic");
		expect(within(form).getByRole("checkbox", { name: "Tool calls" })).toHaveProperty("checked", true);
		expect(within(form).getByRole("checkbox", { name: "Images" })).toHaveProperty("checked", false);
		expect(within(form).getByText("Custom llama-server arguments were replaced by typed options in this version.")).toBeTruthy();
	});

	it("sends the whole set, leaving an automatic option out, and shows the warnings the node answers with", async () => {
		const bodies: unknown[] = [];
		server.use(
			jsonRoute("get", "runtimes/models/options", options()),
			http.put(localApiPath("runtimes/models/options"), async ({ request }) => {
				bodies.push(await request.json());
				return HttpResponse.json(
					options({
						values: {
							"max-model-len": { wholeNumber: 8192 },
							"tool-parser": { choice: "hermes" },
							capabilities: { choices: ["Tools", "Vision"] },
						},
						warnings: [{ message: "The verification was cleared; verify the model again to offer it." }],
					}),
				);
			}),
		);
		renderWithProviders(<LaunchOptionsPanel modelId={modelId} />);

		const form = await screen.findByTestId("launch-options-form");
		const context = within(form).getByRole("textbox", { name: "Context length (tokens)" });
		fireEvent.change(context, { target: { value: "8192" } });
		fireEvent.click(within(form).getByRole("checkbox", { name: "Images" }));
		fireEvent.click(within(form).getByRole("button", { name: "Save options" }));

		await waitFor(() =>
			expect(bodies).toEqual([
				{
					modelId,
					values: {
						"max-model-len": { wholeNumber: 8192 },
						"tool-parser": { choice: "hermes" },
						capabilities: { choices: ["Tools", "Vision"] },
					},
				},
			]),
		);
		expect(await screen.findByText("The verification was cleared; verify the model again to offer it.")).toBeTruthy();
	});

	// A save can clear the verification, which takes the model out of `GET models`: both lists are read again.
	it("re-reads the model lists after a save", async () => {
		server.use(
			jsonRoute("get", "runtimes/models/options", options()),
			jsonRoute("put", "runtimes/models/options", options({ values: { "max-model-len": { wholeNumber: 8192 } } })),
		);
		const queryClient = createTestQueryClient();
		const invalidate = vi.spyOn(queryClient, "invalidateQueries");
		renderWithProviders(<LaunchOptionsPanel modelId={modelId} />, { queryClient });

		const form = await screen.findByTestId("launch-options-form");
		fireEvent.click(within(form).getByRole("button", { name: "Save options" }));

		await waitFor(() =>
			expect(invalidate.mock.calls.map(([filters]) => filters?.queryKey)).toEqual(
				expect.arrayContaining([listLocalModelsQueryKey(), listRuntimeModelsQueryKey()]),
			),
		);
	});

	it("shows the node's refusal of an option beside that option", async () => {
		server.use(
			jsonRoute("get", "runtimes/models/options", options()),
			domainErrorRoute("put", "runtimes/models/options", 400, {
				statusCode: 400,
				message: "One or more errors occurred!",
				errors: [{ name: "values.max-model-len", reason: "The context is larger than this model's native maximum." }],
			}),
		);
		renderWithProviders(<LaunchOptionsPanel modelId={modelId} />);

		const form = await screen.findByTestId("launch-options-form");
		fireEvent.click(within(form).getByRole("button", { name: "Save options" }));

		const context = within(form).getByRole("textbox", { name: "Context length (tokens)" });
		await waitFor(() => expect(context.getAttribute("aria-invalid")).toBe("true"));
		expect(within(form).getByText("The context is larger than this model's native maximum.")).toBeTruthy();
	});

	it("offers no save for options the operator may not change", async () => {
		server.use(jsonRoute("get", "runtimes/models/options", options({ editable: false })));
		renderWithProviders(<LaunchOptionsPanel modelId={modelId} />);

		const form = await screen.findByTestId("launch-options-form");
		expect(within(form).queryByRole("button", { name: "Save options" })).toBeNull();
		expect(within(form).getByRole("textbox", { name: "Context length (tokens)" })).toHaveProperty("disabled", true);
		expect(within(form).getByTestId("launch-options-read-only").textContent).toBe(
			"These options are fixed: a recommended model keeps its tested configuration. Only a model you added yourself can be edited.",
		);
	});
});
