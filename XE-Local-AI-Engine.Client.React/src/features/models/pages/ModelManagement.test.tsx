// @vitest-environment jsdom

import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// Mock the SignalR client the live download-progress hook (useActiveGgufDownloads) opens on mount. The page renders the
// DownloadProgressPanel which mounts that hook; without this the real HubConnectionBuilder throws in jsdom. The
// connection is an inert stub (start/stop resolve, on/off no-op) — these tests assert REST-driven download behavior, not
// live pushes, so no handler needs to be captured here.
vi.mock("@microsoft/signalr", async () => ({
	...(await vi.importActual("@microsoft/signalr")),
	HubConnectionBuilder: vi.fn(function HubConnectionBuilder() {
		const builder = {
			withUrl: vi.fn(() => builder),
			withAutomaticReconnect: vi.fn(() => builder),
			configureLogging: vi.fn(() => builder),
			build: vi.fn(() => ({
				on: vi.fn(),
				off: vi.fn(),
				onreconnected: vi.fn(),
				onreconnecting: vi.fn(),
				onclose: vi.fn(),
				start: vi.fn(() => Promise.resolve()),
				stop: vi.fn(() => Promise.resolve()),
			})),
		};
		return builder;
	}),
	HubConnectionState: { Connected: "Connected", Disconnected: "Disconnected" },
	LogLevel: { Warning: 3 },
}));

// Mock the generated hey-api TanStack layer. The read factories return `{ queryKey, queryFn }` (the queryFn is the
// data source the page renders from); the mutation factories return `{ mutationFn }` the page spreads into
// useMutation. The page spreads every factory result, then layers its own onSuccess
// invalidation. The factory mocks let a test assert the variable shape the page forwarded to the wire.
// Each *QueryKey factory returns a stable single-element key keyed by the operationId so the page's invalidation
// (which calls the same factories) refetches the live query — proving the post-override list refetch. The model-fit
// `getLatestRecommendations` factory is mocked too because the details dialog's Fit tab joins the installed model
// into the latest cached llmfit snapshot.
const { queryFns, mutationFns } = vi.hoisted(() => ({
	queryFns: {
		listLocalModels: vi.fn(),
		getLocalModelDetails: vi.fn(),
		getLatestRecommendations: vi.fn(),
		getGgufImportCapability: vi.fn(),
		getGgufImports: vi.fn(),
		getModelCatalogInfo: vi.fn(),
		getHardwareProfile: vi.fn(),
		getNodeSettings: vi.fn(),
		listRuntimes: vi.fn(),
		listRuntimeModels: vi.fn(),
		searchRuntimes: vi.fn(),
		getRuntimeModelOptions: vi.fn(),
	},
	mutationFns: {
		selectLocalModel: vi.fn(),
		deleteLocalModel: vi.fn(),
		putModelKind: vi.fn(),
		deleteModelKind: vi.fn(),
		cancelGgufDownload: vi.fn(),
		previewGgufImport: vi.fn(),
		startGgufImport: vi.fn(),
		cancelGgufImport: vi.fn(),
		inspectRuntimeArtifact: vi.fn(),
		addRuntimeModel: vi.fn(),
		verifyRuntimeModel: vi.fn(),
		downloadRuntimeModel: vi.fn(),
		cancelRuntimeModelDownload: vi.fn(),
	},
}));

// Centralizes the `_id` discriminator literal (which trips biome's naming-convention rule) in one suppressed spot.
function fakeQueryKey(operationId: string): unknown {
	return [{ _id: operationId }];
}

vi.mock("@/core/api/generated/@tanstack/react-query.gen", () => ({
	listLocalModelsQueryKey: () => fakeQueryKey("listLocalModels"),
	listLocalModelsOptions: () => ({ queryKey: fakeQueryKey("listLocalModels"), queryFn: queryFns.listLocalModels }),
	getLocalModelDetailsQueryKey: () => fakeQueryKey("getLocalModelDetails"),
	getLocalModelDetailsOptions: () => ({
		queryKey: fakeQueryKey("getLocalModelDetails"),
		queryFn: queryFns.getLocalModelDetails,
	}),
	selectLocalModelMutation: () => ({ mutationFn: mutationFns.selectLocalModel }),
	deleteLocalModelMutation: () => ({ mutationFn: mutationFns.deleteLocalModel }),
	putModelKindMutation: () => ({ mutationFn: mutationFns.putModelKind }),
	deleteModelKindMutation: () => ({ mutationFn: mutationFns.deleteModelKind }),
	// Model-fit factories consumed transitively by the Fit tab (useLatestRecommendations).
	getLatestRecommendationsOptions: () => ({
		queryKey: fakeQueryKey("getLatestRecommendations"),
		queryFn: queryFns.getLatestRecommendations,
	}),
	refreshRecommendationsMutation: () => ({ mutationFn: vi.fn() }),
	// Catalog info: the tested GGUF's fit on its catalog row.
	getModelCatalogInfoOptions: () => ({
		queryKey: fakeQueryKey("getModelCatalogInfo"),
		queryFn: queryFns.getModelCatalogInfo,
	}),
	// Hardware profile: the tested list observes the shell's profile read to refetch verdicts once the audit exists.
	getHardwareProfileOptions: () => ({
		queryKey: fakeQueryKey("getHardwareProfile"),
		queryFn: queryFns.getHardwareProfile,
	}),
	// GGUF download progress and cancel (the download panel).
	cancelGgufDownloadMutation: () => ({ mutationFn: mutationFns.cancelGgufDownload }),
	// Active-downloads polling endpoint — returns empty list so no downloads are active in tests by default.
	getGgufDownloadsQueryKey: () => fakeQueryKey("getGgufDownloads"),
	getGgufDownloadsOptions: () => ({
		queryKey: fakeQueryKey("getGgufDownloads"),
		queryFn: async () => ({ items: [] }),
	}),
	getGgufImportCapabilityOptions: () => ({
		queryKey: fakeQueryKey("getGgufImportCapability"),
		queryFn: queryFns.getGgufImportCapability,
	}),
	getGgufImportsQueryKey: () => fakeQueryKey("getGgufImports"),
	getGgufImportsOptions: () => ({ queryKey: fakeQueryKey("getGgufImports"), queryFn: queryFns.getGgufImports }),
	previewGgufImportMutation: () => ({ mutationFn: mutationFns.previewGgufImport }),
	startGgufImportMutation: () => ({ mutationFn: mutationFns.startGgufImport }),
	cancelGgufImportMutation: () => ({ mutationFn: mutationFns.cancelGgufImport }),
	// The unified runtimes surface: setup states, every runtime's models, the search over all runtimes, inspect and add.
	getNodeSettingsOptions: () => ({ queryKey: fakeQueryKey("getNodeSettings"), queryFn: queryFns.getNodeSettings }),
	listRuntimesOptions: () => ({ queryKey: fakeQueryKey("listRuntimes"), queryFn: queryFns.listRuntimes }),
	listRuntimeModelsQueryKey: () => fakeQueryKey("listRuntimeModels"),
	listRuntimeModelsOptions: () => ({ queryKey: fakeQueryKey("listRuntimeModels"), queryFn: queryFns.listRuntimeModels }),
	searchRuntimesOptions: (options: unknown) => ({
		queryKey: [{ _id: "searchRuntimes", options }],
		queryFn: () => queryFns.searchRuntimes(options),
	}),
	inspectRuntimeArtifactMutation: () => ({ mutationFn: mutationFns.inspectRuntimeArtifact }),
	addRuntimeModelMutation: () => ({ mutationFn: mutationFns.addRuntimeModel }),
	verifyRuntimeModelMutation: () => ({ mutationFn: mutationFns.verifyRuntimeModel }),
	downloadRuntimeModelMutation: () => ({ mutationFn: mutationFns.downloadRuntimeModel }),
	cancelRuntimeModelDownloadMutation: () => ({ mutationFn: mutationFns.cancelRuntimeModelDownload }),
	// The details dialog's Launch options tab.
	getRuntimeModelOptionsQueryKey: () => fakeQueryKey("getRuntimeModelOptions"),
	getRuntimeModelOptionsOptions: () => ({
		queryKey: fakeQueryKey("getRuntimeModelOptions"),
		queryFn: queryFns.getRuntimeModelOptions,
	}),
	setRuntimeModelOptionsMutation: () => ({ mutationFn: vi.fn() }),
	resetRuntimeModelOptionsMutation: () => ({ mutationFn: vi.fn() }),
}));

const { confirmMock } = vi.hoisted(() => ({ confirmMock: vi.fn() }));
vi.mock("@/core/ui/hooks/useConfirm", () => ({
	useConfirm: () => ({ confirm: confirmMock }),
}));

import { ApiError } from "@/core/api/errors/ApiError";
import { resetSharedHubConnectionsForTest } from "@/core/api/signalr/SharedHubConnection";
import "@/i18n";

import { useGgufBrowseStore } from "@/core/model-downloads/stores/GgufBrowseStore";
import { ModelManagement } from "@/features/models/pages/ModelManagement";
import { renderWithProviders } from "@/test/RenderWithProviders";

const hardwareProfile = {
	totalRamBytes: 34_359_738_368,
	availableRamBytes: 17_179_869_184,
	vramBytes: 8_589_934_592,
	vramKnown: true,
	gpuVendor: "nvidia",
	gpuAccelAvailable: true,
	cpuCores: 16,
	freeDiskBytes: 500_000_000_000,
};

const llamaRuntime = {
	runtimeId: "llamacpp",
	displayName: "llama.cpp",
	formats: ["Gguf"],
	residency: "FitEstimatedPool",
	requiresTurnLease: false,
	verification: "OptionalBadge",
	canManage: false,
	setup: { state: "NotInstalled", install: { isRunning: false } },
};
const vllmRuntime = {
	runtimeId: "vllm",
	displayName: "vLLM",
	formats: ["Safetensors"],
	residency: "FixedFootprintTenant",
	requiresTurnLease: true,
	verification: "RequiredBeforeOffer",
	canManage: true,
	setup: { state: "Ready", install: { isRunning: false } },
};
const vllmModel = {
	routingModelId: "rt:vllm/qwen3.5-9b-nvfp4",
	runtimeId: "vllm",
	artifactKey: "qwen3.5-9b-nvfp4",
	displayName: "Qwen3.5 9B (NVFP4)",
	state: "Downloaded",
	tested: true,
	verification: { verified: false, running: false, budgetSupported: false },
};

// Opens the per-model details dialog by clicking the model-name button in the table, then returns the dialog element.
async function openDetailsDialog(modelName: string): Promise<HTMLElement> {
	fireEvent.click(await screen.findByTestId(`model-details-button-${modelName}`));
	return screen.findByRole("dialog");
}

describe("ModelManagement", () => {
	beforeEach(() => {
		vi.clearAllMocks();
		resetSharedHubConnectionsForTest();
		Object.defineProperty(window, "matchMedia", {
			writable: true,
			value: vi.fn().mockImplementation((query: string) => ({
				matches: false,
				media: query,
				onchange: null,
				addEventListener: vi.fn(),
				removeEventListener: vi.fn(),
				dispatchEvent: vi.fn(),
			})),
		});
		Object.defineProperty(window, "ResizeObserver", {
			writable: true,
			value: class ResizeObserverMock {
				observe = vi.fn();

				unobserve = vi.fn();

				disconnect = vi.fn();
			},
		});
		// jsdom does not implement scrollIntoView; Mantine's Combobox calls it when the override Select dropdown opens,
		// which would otherwise surface as an unhandled rejection from a deferred timer.
		Element.prototype.scrollIntoView = vi.fn();
		queryFns.listLocalModels.mockResolvedValue({
			selectedModelName: "llama3:8b",
			configuredDefaultModelName: "llama3:8b",
			items: [
				{
					modelName: "llama3:8b",
					sizeBytes: 1_073_741_824,
					modifiedAtUtc: Date.UTC(2026, 4, 24),
					family: "llama",
					parameterSize: "8B",
					quantizationLevel: "Q4_0",
					isSelected: true,
					kind: "Chat",
					detectedKind: "Chat",
					capabilities: ["completion", "tools"],
					isOverridden: false,
				},
			],
		});
		queryFns.getLocalModelDetails.mockResolvedValue({
			modelName: "llama3:8b",
			maxContextTokens: 8192,
			template: "{{ .Prompt }}",
			system: null,
			license: "fake",
		});
		queryFns.getLatestRecommendations.mockResolvedValue({ hasCache: false, recommendations: [] });
		mutationFns.selectLocalModel.mockResolvedValue({ selectedModelName: "llama3:8b" });
		mutationFns.deleteLocalModel.mockResolvedValue({ modelName: "llama3:8b", deleted: true });
		mutationFns.putModelKind.mockResolvedValue({
			modelName: "llama3:8b",
			kind: "Embedding",
			detectedKind: "Chat",
			capabilities: ["completion", "tools"],
			isOverridden: true,
		});
		mutationFns.deleteModelKind.mockResolvedValue({
			modelName: "llama3:8b",
			kind: "Chat",
			detectedKind: "Chat",
			capabilities: ["completion", "tools"],
			isOverridden: false,
		});
		// Import and the tested catalog's fit: no capability, no tested models.
		queryFns.getGgufImportCapability.mockResolvedValue({ available: false });
		queryFns.getGgufImports.mockResolvedValue({ items: [] });
		queryFns.getModelCatalogInfo.mockResolvedValue({
			catalogVersion: "2026.10.2",
			source: "bundled",
			modelCount: 45,
			refreshSourceConfigured: false,
			testedModels: [],
		});
		queryFns.getHardwareProfile.mockResolvedValue(hardwareProfile);
		queryFns.getNodeSettings.mockResolvedValue({ uiMode: "advanced" });
		queryFns.listRuntimes.mockResolvedValue({ runtimes: [llamaRuntime, vllmRuntime] });
		queryFns.listRuntimeModels.mockResolvedValue({ models: [], runtimes: [], localPreparations: [] });
		queryFns.searchRuntimes.mockResolvedValue({ sections: [], catalog: [] });
		mutationFns.cancelGgufDownload.mockResolvedValue({ cancelled: true });
		mutationFns.cancelGgufImport.mockResolvedValue({ cancellationRequested: true });
		// The committed search term + the shared in-flight download set survive a remount — reset both so each test
		// starts blank (the in-flight set is shared, since the advisor hands recommendation-row downloads off here).
		useGgufBrowseStore.setState({ browseQuery: "", inFlightDownloads: [] });
		confirmMock.mockResolvedValue(true);
	});

	afterEach(() => {
		cleanup();
		vi.useRealTimers();
	});

	it("renders local models in the table and shows details in the dialog", async () => {
		renderWithProviders(<ModelManagement />);

		// The table row carries the name, size, and the default badge.
		expect((await screen.findAllByText("llama3:8b")).length).toBeGreaterThan(0);
		expect(screen.getByText("1.0 GiB")).toBeTruthy();
		expect(screen.getByText("Default")).toBeTruthy();

		// Details (context length) live in the dialog's Overview tab, not on the page.
		expect(screen.queryByText("Context length: 8,192")).toBeNull();
		const dialog = await openDetailsDialog("llama3:8b");
		expect(await within(dialog).findByText("Context length: 8,192")).toBeTruthy();
	});

	// The list endpoint appends external-provider registrations so the chat picker can offer them, but this page is
	// the model STORE. An external model has no file to delete, no kind override to reset and no store default to hold,
	// so it must never reach the installed table — where every row carries exactly those actions.
	it("keeps external-provider models out of the installed table and its actions", async () => {
		queryFns.listLocalModels.mockResolvedValue({
			selectedModelName: "llama3:8b",
			configuredDefaultModelName: "llama3:8b",
			items: [
				{
					modelName: "llama3:8b",
					sizeBytes: 1_073_741_824,
					modifiedAtUtc: Date.UTC(2026, 4, 24),
					family: "llama",
					parameterSize: "8B",
					quantizationLevel: "Q4_0",
					isSelected: true,
					kind: "Chat",
					detectedKind: "Chat",
					capabilities: ["completion", "tools"],
					isOverridden: false,
				},
				{
					modelName: "ext:unsloth-box/qwen3-27b",
					provider: "external",
					isSelected: false,
					kind: "Chat",
					detectedKind: "Chat",
					capabilities: ["completion"],
					isOverridden: false,
					externalConnectionId: "unsloth-box",
					externalConnectionName: "Unsloth box",
					declaredLocality: "local",
				},
			],
		});

		renderWithProviders(<ModelManagement />);

		// Wait for the row the list DOES carry, so the absence assertions below are about a rendered table.
		await screen.findByTestId("model-details-button-llama3:8b");

		const table = screen.getByTestId("installed-models-table");
		expect(within(table).queryByText("ext:unsloth-box/qwen3-27b")).toBeNull();
		expect(screen.queryByTestId("model-details-button-ext:unsloth-box/qwen3-27b")).toBeNull();
		expect(screen.queryByLabelText("Delete ext:unsloth-box/qwen3-27b")).toBeNull();
		expect(screen.queryByLabelText("Set ext:unsloth-box/qwen3-27b as default")).toBeNull();
	});

	// A node-run model's name is its routing id `rt:{runtimeId}/{artifactKey}`, and the list gives a GGUF no display label.
	// The page names it by its artifact key, while every request keeps sending the routing id.
	it("names a node-run model without its runtime scheme and keeps the routing id on the wire", async () => {
		const routingId = "rt:llamacpp/unsloth/Qwen3.5-9B-GGUF:Q4_K_M";
		const shownName = "unsloth/Qwen3.5-9B-GGUF:Q4_K_M";
		queryFns.listLocalModels.mockResolvedValue({
			selectedModelName: routingId,
			configuredDefaultModelName: routingId,
			items: [
				{
					modelName: routingId,
					provider: "engine",
					runtimeId: "llamacpp",
					artifactKey: shownName,
					displayLabel: null,
					isSelected: true,
					kind: "Chat",
					detectedKind: "Chat",
					capabilities: ["completion"],
					isOverridden: false,
				},
			],
		});
		queryFns.getLocalModelDetails.mockResolvedValue({ modelName: routingId, maxContextTokens: 8192 });

		renderWithProviders(<ModelManagement />);

		const table = await screen.findByTestId("installed-models-table");
		expect((await within(table).findAllByText(shownName)).length).toBeGreaterThan(0);
		expect(within(table).queryAllByText(/rt:llamacpp\//)).toHaveLength(0);
		expect(screen.getAllByLabelText(`View ${shownName} details`).length).toBeGreaterThan(0);
		expect(screen.getAllByLabelText(`Delete ${shownName}`).length).toBeGreaterThan(0);

		fireEvent.click(screen.getAllByLabelText(`Set ${shownName} as default`)[0]!);
		await waitFor(() => expect(mutationFns.selectLocalModel.mock.calls[0]?.[0]).toEqual({ body: { modelName: routingId } }));

		const dialog = await openDetailsDialog(routingId);
		expect(within(dialog).getByRole("heading", { name: shownName })).toBeTruthy();
	});

	it("selects and deletes models through the generated mutations", async () => {
		renderWithProviders(<ModelManagement />);
		await screen.findByLabelText("Set llama3:8b as default");

		fireEvent.click(screen.getByLabelText("Set llama3:8b as default"));
		// TanStack v5 passes (variables, context) — assert the first arg carries the generated body shape.
		await waitFor(() => expect(mutationFns.selectLocalModel.mock.calls[0]?.[0]).toEqual({ body: { modelName: "llama3:8b" } }));

		const deleteButton = screen.getAllByLabelText("Delete llama3:8b").find((element) => element.tagName === "BUTTON");
		expect(deleteButton).toBeTruthy();
		fireEvent.click(deleteButton!);
		await waitFor(() => expect(confirmMock).toHaveBeenCalled());
		await waitFor(() => expect(mutationFns.deleteLocalModel.mock.calls[0]?.[0]).toEqual({ path: { modelName: "llama3:8b" } }));
	});

	it("renders the type column with the effective kind badge and capability badges", async () => {
		renderWithProviders(<ModelManagement />);

		const kindBadge = await screen.findByTestId("model-kind-badge-llama3:8b");
		expect(kindBadge.textContent).toContain("Chat");
		// Raw capabilities surface as read-only badges in the table.
		expect(screen.getByText("Tools")).toBeTruthy();
		// A non-overridden model shows no "reset to detected" affordance, and the table no longer carries the override
		// Select (it moved into the details dialog).
		expect(screen.queryByLabelText("Reset llama3:8b type to detected")).toBeNull();
		expect(screen.queryByLabelText("Override type for llama3:8b")).toBeNull();
	});

	it("overrides a model kind through the dialog Type tab and reflects the refetched (overridden) row", async () => {
		// First list shows the detected Chat kind. The post-override refetch returns the OVERRIDDEN row, so the badge
		// must update from the refetch — not from the mutation response (which the page intentionally does not trust).
		const overriddenRow = {
			modelName: "llama3:8b",
			sizeBytes: 1_073_741_824,
			modifiedAtUtc: Date.UTC(2026, 4, 24),
			family: "llama",
			parameterSize: "8B",
			quantizationLevel: "Q4_0",
			isSelected: true,
			kind: "Embedding",
			detectedKind: "Chat",
			capabilities: ["completion", "tools"],
			isOverridden: true,
		};
		queryFns.listLocalModels
			.mockResolvedValueOnce({
				selectedModelName: "llama3:8b",
				configuredDefaultModelName: "llama3:8b",
				items: [{ ...overriddenRow, kind: "Chat", isOverridden: false }],
			})
			.mockResolvedValue({
				selectedModelName: "llama3:8b",
				configuredDefaultModelName: "llama3:8b",
				items: [overriddenRow],
			});

		renderWithProviders(<ModelManagement />);

		const dialog = await openDetailsDialog("llama3:8b");
		fireEvent.click(within(dialog).getByRole("tab", { name: "Type" }));

		// Open the override Select (now inside the dialog Type tab) and choose Embedding. Mantine's Select associates the
		// aria-label with more than one node, so target the input element explicitly.
		const select = within(dialog)
			.getAllByLabelText("Override type for llama3:8b")
			.find((element) => element.tagName === "INPUT");
		expect(select).toBeTruthy();
		fireEvent.click(select!);
		fireEvent.click(await screen.findByRole("option", { name: "Embedding" }));

		await waitFor(() =>
			expect(mutationFns.putModelKind.mock.calls[0]?.[0]).toEqual({
				path: { modelName: "llama3:8b" },
				body: { kind: "Embedding" },
			}),
		);
		// The list is refetched after the override so lazy detection refreshes the row.
		await waitFor(() => expect(queryFns.listLocalModels).toHaveBeenCalledTimes(2));
		// The dialog badge reflects the refetched overridden row, and the reset affordance now appears.
		await waitFor(() => expect(within(dialog).getByTestId("model-kind-badge-llama3:8b").textContent).toContain("Embedding"));
		expect(within(dialog).getByLabelText("Reset llama3:8b type to detected")).toBeTruthy();
	});

	it("shows a reset-to-detected action only for overridden models and resets through the generated mutation", async () => {
		queryFns.listLocalModels.mockResolvedValue({
			selectedModelName: "llama3:8b",
			configuredDefaultModelName: "llama3:8b",
			items: [
				{
					modelName: "llama3:8b",
					sizeBytes: 1_073_741_824,
					modifiedAtUtc: Date.UTC(2026, 4, 24),
					family: "llama",
					parameterSize: "8B",
					quantizationLevel: "Q4_0",
					isSelected: true,
					// Operator overrode this chat model to Embedding — effective kind differs from detected.
					kind: "Embedding",
					detectedKind: "Chat",
					capabilities: ["completion", "tools"],
					isOverridden: true,
				},
			],
		});

		renderWithProviders(<ModelManagement />);

		// Overridden models keep a quick reset affordance directly in the table row.
		const resetButton = await screen.findByLabelText("Reset llama3:8b type to detected");
		fireEvent.click(resetButton);

		await waitFor(() => expect(mutationFns.deleteModelKind.mock.calls[0]?.[0]).toEqual({ path: { modelName: "llama3:8b" } }));
	});

	it("renders the empty installed list for a successful, empty answer", async () => {
		queryFns.listLocalModels.mockResolvedValue({
			selectedModelName: null,
			configuredDefaultModelName: "llama3:8b",
			items: [],
		});

		renderWithProviders(<ModelManagement />);

		expect(await screen.findByText("No local models found.")).toBeTruthy();
		expect(screen.queryByRole("alert")).toBeNull();
	});

	it("shows a failed list read as an error, never as the empty list", async () => {
		queryFns.listLocalModels.mockRejectedValue(new Error("list failed"));

		renderWithProviders(<ModelManagement />);

		expect(await screen.findByRole("alert")).toBeTruthy();
		expect(screen.queryByText("No local models found.")).toBeNull();
	});

	it("shows license and template in the dialog License tab", async () => {
		renderWithProviders(<ModelManagement />);

		// No dialog is open initially, and there is no inline "Show full / Show less" expander.
		expect(screen.queryByRole("dialog")).toBeNull();
		expect(screen.queryByRole("button", { name: /show full/i })).toBeNull();

		const dialog = await openDetailsDialog("llama3:8b");
		fireEvent.click(within(dialog).getByRole("tab", { name: /license/i }));

		// The License tab carries BOTH the template and the license. Awaited, not read synchronously: the tab is opened
		// the moment the dialog exists, and the details this panel renders arrive from their own request afterwards.
		expect((await within(dialog).findByTestId("model-template-content")).textContent).toContain("{{ .Prompt }}");
		expect(within(dialog).getByTestId("model-license-content").textContent).toContain("fake");
	});

	it("joins the installed model into the latest llmfit snapshot in the Fit tab", async () => {
		queryFns.getLatestRecommendations.mockResolvedValue({
			hasCache: true,
			lastRefreshedAtUtc: Date.UTC(2026, 4, 24),
			recommendations: [
				{
					rank: 1,
					modelName: "llama3:8b",
					providerModelName: "llama3:8b",
					pullModelName: "llama3:8b",
					score: 8.4,
					fitLevel: "Good",
					runMode: "gpu",
					estimatedTokensPerSecond: 42,
					requiredRamMb: 6144,
					requiredVramMb: 4096,
					contextTokens: 8192,
					quantization: "Q4_0",
					isInstalled: true,
				},
			],
		});

		renderWithProviders(<ModelManagement />);

		const dialog = await openDetailsDialog("llama3:8b");
		fireEvent.click(within(dialog).getByRole("tab", { name: "Fit" }));

		const result = await within(dialog).findByTestId("model-fit-result");
		expect(result.textContent).toContain("8.4");
		expect(within(dialog).getByText("Good")).toBeTruthy();
		// The rank badge and the metric labels resolve through i18n (this file initializes it), so a missing key would
		// surface the raw `pages.modelFit....` path here instead of the bundle text.
		expect(result.textContent).toContain("Rank #1");
		expect(result.textContent).toContain("Req. RAM");
		// Panel-scoped, deliberately not the table column's "Quant" abbreviation.
		expect(result.textContent).toContain("Quantization");
		expect(result.textContent).not.toContain("pages.modelFit");
	});

	// F2: a vLLM model is listed beside the GGUFs, named by its display name with its runtime, and asks to be verified.
	it("lists a vLLM model with its runtime and asks to verify it before use", async () => {
		queryFns.listRuntimeModels.mockResolvedValue({ models: [vllmModel], runtimes: [], localPreparations: [] });
		mutationFns.verifyRuntimeModel.mockResolvedValue({ verified: false, running: true, budgetSupported: false });

		renderWithProviders(<ModelManagement />);

		const table = await screen.findByTestId("installed-models-table");
		expect((await within(table).findAllByText("Qwen3.5 9B (NVFP4)")).length).toBeGreaterThan(0);
		expect(within(table).getAllByText("vLLM").length).toBeGreaterThan(0);
		expect(within(table).getAllByText("Verify to use").length).toBeGreaterThan(0);
		expect(within(table).getAllByText("Tested configuration").length).toBeGreaterThan(0);
		// Not offered yet, so it cannot be the default.
		expect(screen.queryByLabelText("Set Qwen3.5 9B (NVFP4) as default")).toBeNull();

		fireEvent.click(screen.getAllByLabelText("Verify Qwen3.5 9B (NVFP4) on this node")[0]!);
		await waitFor(() =>
			expect(mutationFns.verifyRuntimeModel.mock.calls[0]?.[0]).toEqual({ body: { modelId: "rt:vllm/qwen3.5-9b-nvfp4" } }),
		);
	});

	it("marks a model verified on this node once its load test passed", async () => {
		queryFns.listRuntimeModels.mockResolvedValue({
			models: [{ ...vllmModel, verification: { verified: true, running: false, budgetSupported: false } }],
			runtimes: [],
			localPreparations: [],
		});

		renderWithProviders(<ModelManagement />);

		const table = await screen.findByTestId("installed-models-table");
		expect((await within(table).findAllByText("Verified on this node")).length).toBeGreaterThan(0);
		expect(within(table).queryByText("Verify to use")).toBeNull();
	});

	// C-2: what the old vLLM card showed: download progress, the budget badge, when it was verified, unrecorded directories.
	it("shows a download's progress, the verification's time and budget, and the directories no record accounts for", async () => {
		queryFns.listRuntimeModels.mockResolvedValue({
			models: [
				{ ...vllmModel, state: "Downloading", downloadedBytes: 536_870_912, totalBytes: 1_073_741_824, verification: null },
				{
					...vllmModel,
					routingModelId: "rt:vllm/other",
					artifactKey: "other",
					displayName: "Other",
					verification: { verified: true, verifiedAtUtc: "2026-11-30T10:44:46Z", running: false, budgetSupported: true },
				},
			],
			runtimes: [{ runtimeId: "vllm", unrecordedDirectories: ["/models/vllm/stray"] }],
			localPreparations: [],
		});

		renderWithProviders(<ModelManagement />);

		const table = await screen.findByTestId("installed-models-table");
		expect((await within(table).findAllByText("512.0 MiB of 1.0 GiB")).length).toBeGreaterThan(0);
		expect(within(table).getAllByText("Thinking budget supported").length).toBeGreaterThan(0);
		// Visible text, not a hover-only tooltip, so keyboard and touch users read it too (F-5).
		expect(within(table).getAllByText(/^Verified .*2026/).length).toBeGreaterThan(0);
		const unrecorded = screen.getByTestId("runtime-unrecorded-vllm");
		expect(within(unrecorded).getByText("Unrecorded model directories. The node never deletes these.")).toBeTruthy();
		expect(within(unrecorded).getByText("/models/vllm/stray")).toBeTruthy();
	});

	const strataRuntime = {
		...vllmRuntime,
		runtimeId: "strata",
		displayName: "Strata",
		formats: ["Gguf"],
		residency: "ExclusiveDevice",
	};
	const preparation = {
		runtimeId: "strata",
		sourceArtifactKey: "local/qwen:ud",
		artifactKey: "Qwen3.6-35B-A3B-UD-Q4_K_M",
		sourceSha256: "c".repeat(64),
		manifestDigest: "a".repeat(64),
		derivedBytes: 9843846,
		requiredFreeBytes: 2147483648,
		registrations: 0,
		reclaimableBytes: 0,
		prepared: false,
	};

	it("confirms local preparation with the current digest and bytes and omits remote Strata search", async () => {
		queryFns.listRuntimes.mockResolvedValue({ runtimes: [strataRuntime] });
		queryFns.listRuntimeModels.mockResolvedValue({ models: [], runtimes: [], localPreparations: [preparation] });
		mutationFns.addRuntimeModel.mockResolvedValue({ routingModelId: `rt:strata/${preparation.artifactKey}` });
		confirmMock.mockResolvedValueOnce(false);
		renderWithProviders(<ModelManagement />, { withRouter: true });
		const button = await screen.findByRole("button", { name: "Prepare for Strata" });
		expect(screen.queryByTestId("runtime-section-strata")).toBeNull();
		fireEvent.click(button);
		await waitFor(() =>
			expect(confirmMock).toHaveBeenCalledWith(
				expect.objectContaining({ description: expect.stringContaining("local/qwen:ud") }),
			),
		);
		expect(mutationFns.addRuntimeModel).not.toHaveBeenCalled();
		fireEvent.click(button);
		await waitFor(() =>
			expect(mutationFns.addRuntimeModel.mock.calls[0]?.[0]).toEqual({
				body: {
					runtimeId: "strata",
					sourceArtifactKey: "local/qwen:ud",
					manifestDigest: preparation.manifestDigest,
					confirmedDerivedBytes: preparation.derivedBytes,
				},
			}),
		);
	});

	it("shows verification progress without stale failures or redundant preparation controls", async () => {
		const routingModelId = `rt:strata/${preparation.artifactKey}`;
		queryFns.listRuntimes.mockResolvedValue({ runtimes: [strataRuntime] });
		queryFns.listRuntimeModels.mockResolvedValue({
			models: [
				{
					runtimeId: "strata",
					artifactKey: preparation.artifactKey,
					routingModelId,
					displayName: "Qwen",
					state: "Downloaded",
					verification: { running: true, verified: false, budgetSupported: false },
					lastFailure: "Previous load failed.",
				},
			],
			runtimes: [],
			localPreparations: [{ ...preparation, prepared: true, registrations: 1 }],
		});
		renderWithProviders(<ModelManagement />, { withRouter: true });
		expect((await screen.findAllByText("Prepared")).length).toBeGreaterThan(0);
		expect(screen.getAllByText("Verifying…").length).toBeGreaterThan(0);
		expect(screen.queryByText("Previous load failed.")).toBeNull();
		expect(screen.queryByText("Use a local model with Strata")).toBeNull();
	});

	it("shows a real preparation phase and cancels that generation through its routing id", async () => {
		const routingModelId = `rt:strata/${preparation.artifactKey}`;
		queryFns.listRuntimes.mockResolvedValue({
			runtimes: [{ ...strataRuntime, setup: { ...strataRuntime.setup, server: { phase: "Packing", routingModelId } } }],
		});
		queryFns.listRuntimeModels.mockResolvedValue({
			models: [
				{ runtimeId: "strata", artifactKey: preparation.artifactKey, routingModelId, displayName: "Qwen", state: "Downloading" },
			],
			runtimes: [],
			localPreparations: [preparation],
		});
		mutationFns.cancelRuntimeModelDownload.mockResolvedValue({});
		renderWithProviders(<ModelManagement />, { withRouter: true });
		expect(await screen.findByText("Packing experts")).toBeTruthy();
		fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
		await waitFor(() =>
			expect(mutationFns.cancelRuntimeModelDownload.mock.calls[0]?.[0]).toEqual({ body: { modelId: routingModelId } }),
		);
	});

	it("sends the preparation receipt only after confirming the original and the affected files", async () => {
		const modelName = "rt:llamacpp/local/qwen:ud";
		const removalConfirmation = "d".repeat(64);
		queryFns.listRuntimes.mockResolvedValue({ runtimes: [llamaRuntime, strataRuntime] });
		queryFns.listLocalModels.mockResolvedValue({
			items: [
				{
					modelName,
					runtimeId: "llamacpp",
					artifactKey: "local/qwen:ud",
					kind: "Chat",
					detectedKind: "Chat",
					capabilities: ["completion"],
				},
			],
		});
		queryFns.listRuntimeModels.mockResolvedValue({
			models: [],
			runtimes: [],
			localPreparations: [
				{ ...preparation, prepared: true, registrations: 1, reclaimableBytes: preparation.derivedBytes, removalConfirmation },
			],
		});
		renderWithProviders(<ModelManagement />, { withRouter: true });
		await screen.findByRole("button", { name: "Reuse prepared files" });
		fireEvent.click(screen.getByRole("button", { name: "Delete local/qwen:ud" }));
		await waitFor(() =>
			expect(confirmMock).toHaveBeenCalledWith(
				expect.objectContaining({ description: expect.stringContaining("prepared Strata files") }),
			),
		);
		await waitFor(() =>
			expect(mutationFns.deleteLocalModel.mock.calls[0]?.[0]).toEqual({
				path: { modelName },
				query: { confirmedPreparation: removalConfirmation },
			}),
		);
	});

	// U10: before the runtimes listing answers, a row names its runtime and shows a loading state, never the raw id.
	it("names a row's runtime and shows its state loading before the runtimes listing answers", async () => {
		queryFns.listLocalModels.mockResolvedValue({
			items: [
				{
					modelName: "rt:llamacpp/org/m:Q4_K_M",
					runtimeId: "llamacpp",
					artifactKey: "org/m:Q4_K_M",
					isSelected: false,
					kind: "Chat",
					detectedKind: "Chat",
					capabilities: [],
					isOverridden: false,
				},
			],
		});
		queryFns.listRuntimes.mockReturnValue(new Promise(() => undefined));
		queryFns.listRuntimeModels.mockReturnValue(new Promise(() => undefined));

		renderWithProviders(<ModelManagement />);

		const table = await screen.findByTestId("installed-models-table");
		expect((await within(table).findAllByText("llama.cpp")).length).toBeGreaterThan(0);
		expect(within(table).queryByText("llamacpp")).toBeNull();
		expect(within(table).getAllByLabelText("Reading the model state…").length).toBeGreaterThan(0);
	});

	// C-9: a model the list does not offer has no details, kind or fit yet; its dialog shows only its launch options.
	it("opens only the launch options of a model the list does not offer, and reads no details for it", async () => {
		queryFns.listRuntimeModels.mockResolvedValue({ models: [vllmModel], runtimes: [], localPreparations: [] });
		queryFns.getRuntimeModelOptions.mockResolvedValue({
			modelId: vllmModel.routingModelId,
			fields: [],
			values: {},
			editable: false,
			notices: [],
			warnings: [],
		});

		renderWithProviders(<ModelManagement />);

		const dialog = await openDetailsDialog(vllmModel.routingModelId);
		expect(
			within(dialog)
				.getAllByRole("tab")
				.map((tab) => tab.textContent),
		).toEqual(["Launch options"]);
		expect(await within(dialog).findByText("This runtime has no launch options for this model.")).toBeTruthy();
		expect(queryFns.getLocalModelDetails).not.toHaveBeenCalled();
	});

	// F1: a details read the node refuses shows the node's reason instead of a dialog of Unknown fields.
	it("shows the server's refusal in the details dialog", async () => {
		queryFns.getLocalModelDetails.mockRejectedValue(new ApiError(400, { detail: "Invalid model identifier" } as never));

		renderWithProviders(<ModelManagement />);

		const dialog = await openDetailsDialog("llama3:8b");
		expect(await within(dialog).findByText("Invalid model identifier")).toBeTruthy();
	});

	// Simple mode (Q-E): the installed list holds only models of runtimes that are ready.
	it("lists only the models of ready runtimes in simple mode", async () => {
		queryFns.getNodeSettings.mockResolvedValue({ uiMode: "simple" });
		queryFns.listRuntimes.mockResolvedValue({
			runtimes: [llamaRuntime, { ...vllmRuntime, setup: { state: "NotInstalled", install: { isRunning: false } } }],
		});
		queryFns.listRuntimeModels.mockResolvedValue({ models: [vllmModel], runtimes: [], localPreparations: [] });

		renderWithProviders(<ModelManagement />, { withRouter: true });

		await screen.findByTestId("model-details-button-llama3:8b");
		expect(await screen.findByTestId("runtime-setup-line-vllm")).toBeTruthy();
		expect(screen.queryByTestId("model-details-button-rt:vllm/qwen3.5-9b-nvfp4")).toBeNull();
	});

	it("opens the runtime's inspect step for a hit and adds the confirmed variant", async () => {
		queryFns.searchRuntimes.mockResolvedValue({
			sections: [
				{
					runtimeId: "llamacpp",
					displayName: "llama.cpp",
					formats: ["Gguf"],
					hits: [
						{
							repo: "unsloth/granite-4.1-3b-GGUF",
							downloads: 10,
							likes: 1,
							lastModified: "2026-10-01T00:00:00Z",
							isGated: false,
							isTrustedPublisher: true,
							compatibility: "Servable",
							compatibilityReasons: [],
						},
					],
				},
			],
			catalog: [],
		});
		mutationFns.inspectRuntimeArtifact.mockResolvedValue({
			runtimeId: "llamacpp",
			repo: "unsloth/granite-4.1-3b-GGUF",
			revision: "a".repeat(40),
			isGated: false,
			isTrustedPublisher: true,
			variants: [
				{ id: "granite-Q8_0.gguf", label: "Q8_0", sizeBytes: 3_000_000_000, recommended: false, fit: { verdict: "Tight" } },
				{ id: "granite-Q4_K_M.gguf", label: "Q4_K_M", sizeBytes: 2_000_000_000, recommended: true, fit: { verdict: "Fits" } },
			],
			hasProjector: false,
			refusals: [],
			warnings: [],
			detectedCapabilities: [],
		});
		mutationFns.addRuntimeModel.mockResolvedValue({ routingModelId: "rt:llamacpp/unsloth/granite-4.1-3b-GGUF:Q4_K_M" });

		renderWithProviders(<ModelManagement />);

		fireEvent.click(await screen.findByRole("button", { name: "Add unsloth/granite-4.1-3b-GGUF to llama.cpp" }));
		await waitFor(() =>
			expect(mutationFns.inspectRuntimeArtifact.mock.calls[0]?.[0]).toEqual({
				body: { runtimeId: "llamacpp", repo: "unsloth/granite-4.1-3b-GGUF" },
			}),
		);
		const dialog = await screen.findByRole("dialog");
		fireEvent.click(await within(dialog).findByRole("button", { name: "Add and download (1.9 GiB)" }));
		await waitFor(() =>
			expect(mutationFns.addRuntimeModel.mock.calls[0]?.[0]).toEqual({
				body: {
					runtimeId: "llamacpp",
					repo: "unsloth/granite-4.1-3b-GGUF",
					revision: "a".repeat(40),
					variantId: "granite-Q4_K_M.gguf",
					manifestDigest: undefined,
					confirmedDownloadBytes: 2_000_000_000,
					includeProjector: undefined,
					confirmUnverifiedPublisher: undefined,
				},
			}),
		);
		await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull());
	});

	it("adds a curated vLLM catalog row by its catalog id and shows the tested GGUF's fit", async () => {
		queryFns.getModelCatalogInfo.mockResolvedValue({
			catalogVersion: "2026.10.3",
			source: "bundled",
			modelCount: 1,
			refreshSourceConfigured: false,
			testedModels: [
				{
					id: "qwen3.5-9b",
					displayName: "Qwen3.5 9B",
					publisher: "Qwen",
					ggufRepo: "unsloth/Qwen3.5-9B-GGUF",
					license: "apache-2.0",
					totalParamsB: 9,
					testedQuant: "Q4_K_M",
					testedSizeBytes: 5_000_000_000,
					fitVerdict: "Fits",
				},
			],
		});
		queryFns.searchRuntimes.mockResolvedValue({
			sections: [],
			catalog: [
				{
					catalogModelId: "qwen3.5-9b",
					displayName: "Qwen3.5 9B",
					publisher: "Qwen",
					license: "apache-2.0",
					gguf: { repo: "unsloth/Qwen3.5-9B-GGUF", tested: true, testedQuant: "Q4_K_M", testedSizeBytes: 5_000_000_000 },
					vllm: {
						artifactKey: "qwen3.5-9b-nvfp4",
						catalogModelId: "qwen3.5-9b",
						displayName: "Qwen3.5 9B (NVFP4)",
						repo: "org/Qwen3.5-9B-NVFP4",
						approxDownloadBytes: 8_000_000_000,
						gpuMemoryGiB: 13.4,
						minComputeCapability: "12.0",
					},
				},
			],
		});
		mutationFns.addRuntimeModel.mockResolvedValue({ routingModelId: "rt:vllm/qwen3.5-9b-nvfp4" });

		renderWithProviders(<ModelManagement />);

		const card = await screen.findByTestId("catalog-card-qwen3.5-9b");
		const ggufRow = within(card).getByTestId("catalog-row-gguf");
		expect(await within(ggufRow).findByText("Fits")).toBeTruthy();
		expect(within(ggufRow).getByText("Tested configuration")).toBeTruthy();

		fireEvent.click(within(card).getByRole("button", { name: "Add org/Qwen3.5-9B-NVFP4 to vLLM" }));
		await waitFor(() =>
			expect(mutationFns.addRuntimeModel.mock.calls[0]?.[0]).toEqual({
				body: { runtimeId: "vllm", catalogModelId: "qwen3.5-9b" },
			}),
		);
	});

	it("gates the import action on capability and completes the path-preview-confirm flow", async () => {
		queryFns.getGgufImportCapability.mockResolvedValue({ available: true });
		mutationFns.previewGgufImport.mockResolvedValue({
			modelBaseName: "private-model",
			detectedQuantization: "Q4_K_M",
			canonicalQuantizationChoices: ["Q4_K_M", "Q5_K_M"],
			canonicalModelName: "private-model:Q4_K_M",
			finalFileName: "private-model-Q4_K_M-abc.gguf",
			sizeBytes: 1_048_576,
			sourceDisplayName: "private-model.gguf",
			architecture: "llama",
			ggufVersion: 3,
			warnings: ["Review the chat template."],
			hasSufficientStorage: true,
			previewToken: "opaque-preview",
			expiresAtUtc: "2026-08-14T12:00:00Z",
		});
		mutationFns.startGgufImport.mockResolvedValue({
			operationId: "11111111-1111-1111-1111-111111111111",
			operationKind: "Import",
			modelName: "private-model:Q4_K_M",
		});

		renderWithProviders(<ModelManagement />);
		fireEvent.click(await screen.findByRole("button", { name: "Import model" }));
		const dialog = await screen.findByRole("dialog");
		fireEvent.change(within(dialog).getByPlaceholderText("/path/to/model.gguf"), {
			target: { value: "/private/models/private-model.gguf" },
		});
		fireEvent.click(within(dialog).getByRole("button", { name: "Preview import" }));

		expect(await within(dialog).findByText("private-model.gguf")).toBeTruthy();
		expect(within(dialog).getByText("Review the chat template.")).toBeTruthy();
		fireEvent.click(within(dialog).getByRole("button", { name: "Import model" }));

		await waitFor(() =>
			expect(mutationFns.startGgufImport.mock.calls[0]?.[0]).toEqual({
				body: {
					sourcePath: "/private/models/private-model.gguf",
					previewToken: "opaque-preview",
					modelBaseName: "private-model",
					quantization: "Q4_K_M",
				},
			}),
		);
	});

	it("hides import when capability is unavailable and labels imported provenance from the typed origin", async () => {
		queryFns.listLocalModels.mockResolvedValue({
			items: [
				{
					modelName: "private-model:Q4_K_M",
					provider: "llamacpp",
					origin: "imported",
					isSelected: false,
					kind: "Chat",
					detectedKind: "Chat",
					capabilities: [],
					isReasoningCapable: false,
					isToolCapable: false,
					isOverridden: false,
				},
			],
		});

		renderWithProviders(<ModelManagement />);
		expect(await screen.findByText("Imported")).toBeTruthy();
		expect(screen.queryByRole("button", { name: "Import model" })).toBeNull();
	});

	it("announces import progress, exposes cancellation, and renders failure text only from the safe error code", async () => {
		// The Failed row below carries a fixed updatedAtUtc; terminal statuses are pruned 24h later against the real
		// clock, so pin only Date (timers stay real for findBy*/waitFor).
		vi.useFakeTimers({ toFake: ["Date"], now: Date.parse("2026-08-14T12:00:00Z") });
		queryFns.getGgufImports.mockResolvedValue({
			items: [
				{
					operationId: "22222222-2222-2222-2222-222222222222",
					operationKind: "Import",
					modelName: "copying:Q4_K_M",
					phase: "Copying",
					completedBytes: 5,
					totalBytes: 10,
					startedAtUtc: "2026-08-14T10:00:00Z",
					updatedAtUtc: "2026-08-14T10:00:01Z",
				},
				{
					operationId: "33333333-3333-3333-3333-333333333333",
					operationKind: "Import",
					modelName: "failed:Q4_K_M",
					phase: "Failed",
					errorCode: "SourceNotFound",
					sanitizedMessage: "/private/models/secret.gguf was not found",
					startedAtUtc: "2026-08-14T10:00:00Z",
					updatedAtUtc: "2026-08-14T10:00:01Z",
				},
			],
		});

		renderWithProviders(<ModelManagement />);
		const region = await screen.findByLabelText("Model import status");
		expect(within(region).getByLabelText("Import progress")).toBeTruthy();
		fireEvent.click(within(region).getByRole("button", { name: "Cancel import" }));
		await waitFor(() =>
			expect(mutationFns.cancelGgufImport.mock.calls[0]?.[0]).toEqual({
				path: { operationId: "22222222-2222-2222-2222-222222222222" },
			}),
		);
		expect(within(region).getByText("The selected GGUF file was not found.")).toBeTruthy();
		expect(region.textContent).not.toContain("/private/models");
	});
});
