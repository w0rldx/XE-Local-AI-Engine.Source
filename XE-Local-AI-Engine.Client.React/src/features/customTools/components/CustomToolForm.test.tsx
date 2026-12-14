// @vitest-environment jsdom

import { act, cleanup, fireEvent, screen, waitFor } from "@testing-library/react";
import { createRef } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";

import { CustomToolForm, type CustomToolFormHandle } from "@/features/customTools/components/CustomToolForm";
import { CUSTOM_TOOL_SECRET_SENTINEL, type CustomToolFormValues } from "@/features/customTools/models/CustomToolModels";
import { renderWithProviders } from "@/test/RenderWithProviders";

const validateExecutable = vi.hoisted(() => vi.fn());

vi.mock("@/core/api/generated/@tanstack/react-query.gen", async (importOriginal) => ({
	...(await importOriginal<typeof import("@/core/api/generated/@tanstack/react-query.gen")>()),
	validateExecutableMutation: () => ({ mutationFn: validateExecutable }),
}));

// Save lives in the host dialog's sticky footer and reaches the form through an imperative handle, so "pressing Save"
// in a test means calling ref.submit(). These cases cover the seams the page depends on: validate-then-submit, the
// dirty and acknowledgement callbacks that gate the footer, and the kind switch keeping both drafts alive.

function values(overrides: Partial<CustomToolFormValues> = {}): CustomToolFormValues {
	return {
		name: "",
		description: "",
		kind: "HttpFetch",
		mode: "Fixed",
		enabled: false,
		acknowledged: false,
		allowUnattended: false,
		parameters: [],
		http: { method: "GET", urlTemplate: "", headers: [], bodyTemplate: "", allowedHosts: [], privateHosts: [] },
		command: { executable: "", argsTemplate: [], workingDirectory: "", timeoutSeconds: 0, env: [], detach: false },
		...overrides,
	};
}

function renderForm(overrides: Partial<CustomToolFormValues> = {}, props: Record<string, unknown> = {}) {
	const ref = createRef<CustomToolFormHandle>();
	const onSubmit = vi.fn();
	const view = renderWithProviders(
		<CustomToolForm
			ref={ref}
			initialValues={values(overrides)}
			isSubmitting={false}
			showEnabledToggle={false}
			onSubmit={onSubmit}
			onCancel={vi.fn()}
			{...props}
		/>,
	);
	return { ...view, ref, onSubmit };
}

describe("CustomToolForm", () => {
	afterEach(() => {
		cleanup();
		validateExecutable.mockReset();
	});

	it("shows a verdict or transport error only for the path that was checked", async () => {
		validateExecutable.mockResolvedValueOnce({ ok: true, path: "/first" }).mockRejectedValueOnce(new Error("Probe unavailable"));
		renderForm({ kind: "Command" });
		const input = screen.getByTestId("custom-tool-form-command-executable");
		const validate = screen.getByTestId("custom-tool-form-program-launch-validate");

		fireEvent.change(input, { target: { value: "/first" } });
		fireEvent.click(validate);
		expect(await screen.findByText("Looks good.")).toBeTruthy();
		fireEvent.change(input, { target: { value: "/second" } });
		expect(screen.queryByTestId("custom-tool-form-program-launch-result")).toBeNull();
		fireEvent.click(validate);
		expect(await screen.findByText("Probe unavailable")).toBeTruthy();
		fireEvent.change(input, { target: { value: "" } });
		expect(validate.hasAttribute("disabled")).toBe(true);
		expect(screen.queryByText("Probe unavailable")).toBeNull();
		expect(screen.getByText("Validate the path to confirm it resolves on this host.")).toBeTruthy();
	});

	it("keeps a late validation result attached to the submitted path", async () => {
		let finish!: () => void;
		validateExecutable.mockReturnValueOnce(
			new Promise((resolve) => {
				finish = () => resolve({ ok: false, reason: "Missing program" });
			}),
		);
		const { queryClient } = renderForm({ kind: "Command" });
		const input = screen.getByTestId("custom-tool-form-command-executable");
		fireEvent.change(input, { target: { value: "/old" } });
		fireEvent.click(screen.getByTestId("custom-tool-form-program-launch-validate"));
		await waitFor(() => expect(queryClient.isMutating()).toBe(1));
		fireEvent.change(input, { target: { value: "/new" } });
		finish();
		await waitFor(() => expect(queryClient.isMutating()).toBe(0));
		expect(screen.queryByText("Missing program")).toBeNull();
		fireEvent.change(input, { target: { value: "/old" } });
		expect(await screen.findByText("Missing program")).toBeTruthy();
		fireEvent.change(input, { target: { value: "/new" } });
		expect(screen.queryByText("Missing program")).toBeNull();
	});

	it("always shows the host-execution danger note", () => {
		renderForm();

		expect(screen.getByTestId("custom-tool-form-danger-note")).toBeTruthy();
	});

	it("names the kind and mode choices after their visible labels", () => {
		renderForm();

		expect(screen.getByRole("radiogroup", { name: "Kind" })).toBe(screen.getByTestId("custom-tool-form-kind"));
		expect(screen.getByRole("radiogroup", { name: "Mode" })).toBe(screen.getByTestId("custom-tool-form-mode"));
	});

	// A blank create form must not reach the server; the name error is the one the operator sees first.
	it("blocks submit on an invalid form and surfaces the field error", () => {
		const { ref, onSubmit } = renderForm();

		act(() => ref.current?.submit());

		expect(onSubmit).not.toHaveBeenCalled();
		expect(screen.getByText("Name is required.")).toBeTruthy();
	});

	// The name error text is field-state dependent: empty means "required", non-empty means "the slug rule".
	it("distinguishes a missing name from an invalid slug", () => {
		const { ref } = renderForm({ name: "Bad-Name" });

		act(() => ref.current?.submit());

		expect(screen.getByText(/Use lowercase letters, digits and underscores/)).toBeTruthy();
	});

	it("submits the values once the form is valid", () => {
		const { ref, onSubmit } = renderForm({
			name: "fetch_status",
			description: "Fetches a status page.",
			acknowledged: true,
			http: {
				method: "GET",
				urlTemplate: "https://example.test",
				headers: [],
				bodyTemplate: "",
				allowedHosts: [],
				privateHosts: [],
			},
			command: { executable: "/usr/bin/env", argsTemplate: [], workingDirectory: "", timeoutSeconds: 0, env: [], detach: false },
		});

		act(() => ref.current?.submit());

		expect(onSubmit).toHaveBeenCalledOnce();
		expect(onSubmit.mock.calls[0]?.[0]).toMatchObject({ name: "fetch_status", kind: "HttpFetch" });
	});

	// Regression guard: the empty create form starts with BOTH kind blocks blank, and requiring the inactive one made
	// Save fail with the issue on an off-screen field — no visible error, no save. Filling only the ACTIVE kind's
	// field must be enough. Driven entirely through the UI from CustomToolsPage's real empty values.
	it("submits an HTTP tool with only the active kind's field filled", () => {
		const { ref, onSubmit } = renderForm();

		fireEvent.change(screen.getByTestId("custom-tool-form-name"), { target: { value: "fetch_status" } });
		fireEvent.change(screen.getByTestId("custom-tool-form-description"), { target: { value: "Fetches a status page." } });
		fireEvent.change(screen.getByTestId("custom-tool-form-http-url"), { target: { value: "https://example.test/status" } });
		fireEvent.click(screen.getByRole("checkbox", { name: /I understand these tools can run code/ }));
		act(() => ref.current?.submit());

		expect(onSubmit).toHaveBeenCalledOnce();
		expect(onSubmit.mock.calls[0]?.[0]).toMatchObject({
			name: "fetch_status",
			kind: "HttpFetch",
			command: expect.objectContaining({ executable: "" }),
		});
	});

	// The host dialog gates its Save button on this callback, and the server enforces the same acknowledgement.
	it("reports the acknowledgement state to the host", () => {
		const onAcknowledgedChange = vi.fn();
		renderForm({}, { onAcknowledgedChange });

		expect(onAcknowledgedChange).toHaveBeenLastCalledWith(false);

		fireEvent.click(screen.getByRole("checkbox", { name: /I understand these tools can run code/ }));

		expect(onAcknowledgedChange).toHaveBeenLastCalledWith(true);
	});

	// Drives the page's unsaved-changes guard, so it must stay false until the operator actually edits something.
	it("reports dirtiness only after an edit", () => {
		const onDirtyChange = vi.fn();
		renderForm({}, { onDirtyChange });

		expect(onDirtyChange).toHaveBeenLastCalledWith(false);

		fireEvent.change(screen.getByTestId("custom-tool-form-http-url"), { target: { value: "https://example.test" } });

		expect(onDirtyChange).toHaveBeenLastCalledWith(true);
	});

	it("preserves the surviving parameter row identity when an earlier row is removed", () => {
		renderForm({
			mode: "Parameterized",
			parameters: [
				{ name: "first", type: "string", description: "", required: true },
				{ name: "second", type: "string", description: "", required: true },
			],
		});

		const secondName = screen.getByTestId("custom-tool-form-parameter-name-1") as HTMLInputElement;
		secondName.focus();
		fireEvent.click(screen.getByTestId("custom-tool-form-parameter-remove-0"));

		expect(document.activeElement).toBe(secondName);
		expect(screen.getByTestId("custom-tool-form-parameter-name-0")).toBe(secondName);
	});

	// Only the active kind's editor is on screen; the inactive block keeps its draft so switching back restores it.
	it("shows the HTTP editor for an HttpFetch tool and the command editor for a Command tool", () => {
		const { unmount } = renderForm();
		expect(screen.getByTestId("custom-tool-form-http")).toBeTruthy();
		expect(screen.queryByTestId("custom-tool-form-command")).toBeNull();
		unmount();

		renderForm({ kind: "Command" });
		expect(screen.getByTestId("custom-tool-form-command")).toBeTruthy();
		expect(screen.queryByTestId("custom-tool-form-http")).toBeNull();
	});

	// The secret rows share the explicit keep/clear mechanic with the External Apps variables form. What matters
	// here is that a header's stored secret reaches the submitted definition as the sentinel unless it is cleared on
	// purpose — an emptied box used to send "", which the service writes over the stored value.
	it("keeps a header's stored secret when its box is typed into and emptied, and clears it only on the explicit action", () => {
		const { ref, onSubmit } = renderForm({
			name: "tool",
			description: "Calls an API with a stored token.",
			acknowledged: true,
			http: {
				method: "GET",
				urlTemplate: "https://api.example.com",
				headers: [{ name: "Authorization", value: CUSTOM_TOOL_SECRET_SENTINEL, isSecret: true }],
				bodyTemplate: "",
				allowedHosts: [],
				privateHosts: [],
			},
		});

		const value = screen.getByTestId("custom-tool-form-http-headers-value-0");
		fireEvent.change(value, { target: { value: "typed" } });
		fireEvent.change(value, { target: { value: "" } });
		act(() => ref.current?.submit());

		expect(onSubmit.mock.calls[0]?.[0].http.headers[0].value).toBe(CUSTOM_TOOL_SECRET_SENTINEL);

		fireEvent.click(screen.getByTestId("custom-tool-form-http-headers-value-0-clear"));
		expect(screen.getByTestId("custom-tool-form-http-headers-value-0-cleared")).toBeTruthy();
		act(() => ref.current?.submit());

		expect(onSubmit.mock.calls[1]?.[0].http.headers[0].value).toBe("");
	});

	// The rows keep their test ids positional, so a survivor is RENUMBERED when an earlier row goes. A pending clear
	// belongs to the row, not to its position: keyed on the test id, the survivor silently forgot it had a stored
	// secret and hid the warning and Undo while still submitting "".
	it("keeps a pending clear on the surviving secret row when an earlier row is removed", () => {
		const { ref, onSubmit } = renderForm({
			name: "tool",
			description: "Calls an API with two stored secrets.",
			acknowledged: true,
			http: {
				method: "GET",
				urlTemplate: "https://api.example.com",
				headers: [
					{ name: "X-First", value: CUSTOM_TOOL_SECRET_SENTINEL, isSecret: true },
					{ name: "Authorization", value: CUSTOM_TOOL_SECRET_SENTINEL, isSecret: true },
				],
				bodyTemplate: "",
				allowedHosts: [],
				privateHosts: [],
			},
		});

		fireEvent.click(screen.getByTestId("custom-tool-form-http-headers-value-1-clear"));
		fireEvent.click(screen.getByTestId("custom-tool-form-http-headers-remove-0"));

		const survivor = screen.getByTestId("custom-tool-form-http-headers-name-0") as HTMLInputElement;
		expect(survivor.value).toBe("Authorization");
		expect(screen.getByTestId("custom-tool-form-http-headers-value-0-cleared")).toBeTruthy();
		expect(screen.getByTestId("custom-tool-form-http-headers-value-0-undo")).toBeTruthy();

		act(() => ref.current?.submit());
		expect(onSubmit.mock.calls[0]?.[0].http.headers).toHaveLength(1);
		expect(onSubmit.mock.calls[0]?.[0].http.headers[0].value).toBe("");
	});
});

describe("CustomToolForm unattended use and private hosts", () => {
	afterEach(cleanup);

	it("keeps the unattended option off until the tool is acknowledged and in Fixed mode", () => {
		renderForm({ mode: "Parameterized" });

		const checkbox = screen.getByTestId("custom-tool-form-allow-unattended") as HTMLInputElement;
		expect(checkbox.disabled).toBe(true);

		fireEvent.click(screen.getByTestId("custom-tool-form-acknowledge"));
		expect(checkbox.disabled).toBe(true);

		fireEvent.click(screen.getByRole("radio", { name: "Fixed" }));
		expect(checkbox.disabled).toBe(false);
	});

	it("names a program launch in the Command danger note and a request in the HTTP one", () => {
		renderForm({ kind: "Command" });
		expect(screen.getByText(/a program is launched on this machine/)).toBeTruthy();
		expect(screen.getByText(/A workflow may run this exact invocation with nobody present/)).toBeTruthy();
		cleanup();

		renderForm();
		expect(screen.getByText(/the request is sent without asking anyone/)).toBeTruthy();
	});

	it("submits the flag and a listed private host", () => {
		const { ref, onSubmit } = renderForm({
			name: "lights_on",
			description: "Turns the lights on.",
			acknowledged: true,
			http: {
				method: "POST",
				urlTemplate: "http://192.168.1.20:8123/api/services/light/turn_on",
				headers: [],
				bodyTemplate: "",
				allowedHosts: ["192.168.1.20"],
				privateHosts: [],
			},
		});

		fireEvent.click(screen.getByTestId("custom-tool-form-allow-unattended"));
		fireEvent.click(screen.getByTestId("custom-tool-form-http-private-host-add"));
		fireEvent.change(screen.getByRole("textbox", { name: "Private host 1" }), { target: { value: "192.168.1.20" } });
		act(() => ref.current?.submit());

		expect(onSubmit).toHaveBeenCalledTimes(1);
		expect(onSubmit.mock.calls[0]?.[0].allowUnattended).toBe(true);
		expect(onSubmit.mock.calls[0]?.[0].http.privateHosts).toEqual(["192.168.1.20"]);
	});

	it("shows an inline error on a private host that is not an allowed host, and an always-denied one", () => {
		const { ref, onSubmit } = renderForm({
			name: "lights_on",
			description: "Turns the lights on.",
			acknowledged: true,
			http: {
				method: "GET",
				urlTemplate: "https://api.example.com",
				headers: [],
				bodyTemplate: "",
				allowedHosts: ["127.0.0.1"],
				privateHosts: ["192.168.1.20", "127.0.0.1"],
			},
		});

		act(() => ref.current?.submit());

		expect(onSubmit).not.toHaveBeenCalled();
		expect(screen.getByText("Add this host to Allowed hosts as well.")).toBeTruthy();
		expect(screen.getByText(/stay blocked even when listed/)).toBeTruthy();
	});
});

// The form's multi-control rows are the ones a phone-width dialog (~358px of body) cannot fit on one line. An <input>
// will not shrink below its intrinsic width, so a row that forbids wrapping overflows the dialog rather than squeezing.
// Each row therefore wraps, with a flex basis on the inputs deciding where it breaks.
describe("CustomToolForm narrow-width row layout", () => {
	afterEach(cleanup);

	it("lets a parameter row wrap and gives its inputs a flex basis", () => {
		renderForm({ mode: "Parameterized", parameters: [{ name: "city", type: "string", description: "", required: true }] });

		const row = screen.getByTestId("custom-tool-form-parameter-row-0");

		expect(row.style.getPropertyValue("--group-wrap")).not.toBe("nowrap");
		expect(row.querySelector<HTMLElement>(".mantine-TextInput-root")?.style.flexBasis).toBe("140px");
		expect(row.querySelector<HTMLElement>(".mantine-Select-root")?.style.flexBasis).toBe("110px");
	});

	it("lets a header/secret row wrap and gives its inputs a flex basis", () => {
		renderForm({
			http: {
				method: "GET",
				urlTemplate: "",
				headers: [{ name: "Authorization", value: "", isSecret: true }],
				bodyTemplate: "",
				allowedHosts: [],
				privateHosts: [],
			},
		});

		const row = screen.getByTestId("custom-tool-form-http-headers-row-0");
		const name = row.querySelector<HTMLElement>(".mantine-TextInput-root");
		// A secret row's value column is `StoredSecretInput`, whose Stack carries the column's flex, not the input.
		const value = screen.getByTestId("custom-tool-form-http-headers-value-0-column");

		expect(row.style.getPropertyValue("--group-wrap")).not.toBe("nowrap");
		expect(name?.style.flexBasis).toBe("140px");
		expect(value.style.flexBasis).toBe("200px");
	});

	// One case for the whole folder of row editors: their placeholders are example values ("city", "api.example.com",
	// "--city={city}"), so every box in a repeated row reached a screen reader as an unnamed text field.
	// Every row of a list renders the same boxes, so a name shared across rows leaves a screen-reader user hearing
	// "Value, edit text" twice with nothing telling the rows apart. Each list therefore carries two rows here: the
	// assertion is worthless unless row 1 and row 2 answer to different names.
	it("numbers every box in the parameter, host and header row editors", () => {
		renderForm({
			mode: "Parameterized",
			parameters: [
				{ name: "city", type: "string", description: "", required: true },
				{ name: "days", type: "number", description: "", required: false },
			],
			http: {
				method: "GET",
				urlTemplate: "https://{host}/forecast",
				headers: [
					{ name: "Authorization", value: "", isSecret: false },
					{ name: "X-Api-Key", value: "", isSecret: true },
				],
				bodyTemplate: "",
				allowedHosts: ["api.example.com", "backup.example.com"],
				privateHosts: [],
			},
		});

		expect(screen.getByRole("textbox", { name: "Parameter 1 name" })).toBeTruthy();
		expect(screen.getByRole("textbox", { name: "Parameter 2 name" })).toBeTruthy();
		expect(screen.getByRole("textbox", { name: "Parameter 1 description" })).toBeTruthy();
		expect(screen.getByRole("textbox", { name: "Parameter 2 description" })).toBeTruthy();
		// By role, not by label: Mantine mirrors a Select's aria-label onto its options listbox as well as its input.
		expect(screen.getByRole("combobox", { name: "Parameter 1 type" })).toBeTruthy();
		expect(screen.getByRole("combobox", { name: "Parameter 2 type" })).toBeTruthy();
		expect(screen.getByRole("button", { name: "Remove parameter 1" })).toBeTruthy();
		expect(screen.getByRole("button", { name: "Remove parameter 2" })).toBeTruthy();

		expect(screen.getByRole("textbox", { name: "Allowed host 1" })).toBeTruthy();
		expect(screen.getByRole("textbox", { name: "Allowed host 2" })).toBeTruthy();
		expect(screen.getByRole("button", { name: "Remove allowed host 2" })).toBeTruthy();

		expect(screen.getByRole("textbox", { name: "Row 1 name" })).toBe(screen.getByTestId("custom-tool-form-http-headers-name-0"));
		expect(screen.getByRole("textbox", { name: "Row 1 value" })).toBeTruthy();
		expect(screen.getByRole("textbox", { name: "Row 2 name" })).toBeTruthy();
		// A secret row swaps in the shared stored-secret box, which has to carry the same numbered name.
		expect(screen.getByLabelText("Row 2 value")).toBe(screen.getByTestId("custom-tool-form-http-headers-value-1"));
		expect(screen.getByRole("button", { name: "Remove row 2" })).toBeTruthy();
	});

	it("numbers every box in the command argument and environment row editors", () => {
		renderForm({
			kind: "Command",
			command: {
				executable: "/opt/tool",
				argsTemplate: ["--city={city}", "--days={days}"],
				workingDirectory: "",
				timeoutSeconds: 0,
				env: [
					{ name: "TOKEN", value: "", isSecret: false },
					{ name: "REGION", value: "", isSecret: false },
				],
				detach: false,
			},
		});

		expect(screen.getByRole("textbox", { name: "Argument 1" })).toBe(screen.getByTestId("custom-tool-form-command-arg-0"));
		expect(screen.getByRole("textbox", { name: "Argument 2" })).toBe(screen.getByTestId("custom-tool-form-command-arg-1"));
		expect(screen.getByRole("button", { name: "Remove argument 2" })).toBeTruthy();

		expect(screen.getByRole("textbox", { name: "Row 1 name" })).toBe(screen.getByTestId("custom-tool-form-command-env-name-0"));
		expect(screen.getByRole("textbox", { name: "Row 2 name" })).toBe(screen.getByTestId("custom-tool-form-command-env-name-1"));
		expect(screen.getByRole("textbox", { name: "Row 1 value" })).toBeTruthy();
		expect(screen.getByRole("textbox", { name: "Row 2 value" })).toBeTruthy();
		expect(screen.getByRole("button", { name: "Remove row 1" })).toBeTruthy();
	});

	it("lets the executable path and its Validate button wrap", () => {
		renderForm({ kind: "Command" });

		const row = screen.getByTestId("custom-tool-form-program-launch-row");

		expect(row.style.getPropertyValue("--group-wrap")).not.toBe("nowrap");
		expect(row.querySelector<HTMLElement>(".mantine-TextInput-root")?.style.flexBasis).toBe("220px");
	});

	it("zeroes and locks the timeout when the launch is detached, and submits the flag", () => {
		const { ref, onSubmit } = renderForm({
			name: "open_word",
			description: "Opens Word.",
			acknowledged: true,
			kind: "Command",
			command: {
				executable: "/usr/bin/word",
				argsTemplate: [],
				workingDirectory: "",
				timeoutSeconds: 30,
				env: [],
				detach: false,
			},
		});

		fireEvent.click(screen.getByTestId("custom-tool-form-command-detach"));

		const timeout = screen.getByTestId("custom-tool-form-command-timeout") as HTMLInputElement;
		expect(timeout.value).toBe("0");
		expect(timeout.disabled).toBe(true);
		expect(
			screen.getByText("The program is started and not waited for; a crash within the first moment is reported."),
		).toBeTruthy();

		act(() => ref.current?.submit());

		expect(onSubmit).toHaveBeenCalledTimes(1);
		expect(onSubmit.mock.calls[0]?.[0].command).toMatchObject({ detach: true, timeoutSeconds: 0 });
	});
});
