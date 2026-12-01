// @vitest-environment jsdom

import { MantineProvider } from "@mantine/core";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { type ReactNode, useState } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type { SaveNodeSettingsResponse } from "@/core/api/generated";

const settingsResponse = {
	maxMessageRequestTimeoutSeconds: 600,
	minMessageRequestTimeoutSeconds: 5,
	maxAllowedMessageRequestTimeoutSeconds: 3600,
	// The node's restart gate, served on both the GET and the PUT; a slice is enough for these page tests.
	restartRequiredFields: [
		"huggingFaceDefaultQuant",
		"llamaChatCacheRamMiB",
		"llamaReadinessTimeoutCapSeconds",
		"schedulerEnabled",
	],
};

const { confirmMock } = vi.hoisted(() => ({ confirmMock: vi.fn() }));
vi.mock("@/core/ui/hooks/useConfirm", () => ({ useConfirm: () => ({ confirm: confirmMock }) }));

const { toastMock } = vi.hoisted(() => ({
	toastMock: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warn: vi.fn(), warning: vi.fn(), progress: vi.fn() },
}));

vi.mock("react-i18next", () => ({
	useTranslation: () => ({
		t: (key: string, fallbackOrVars?: string | Record<string, unknown>, explicitVars?: Record<string, unknown>) => {
			const text = typeof fallbackOrVars === "string" ? fallbackOrVars : key;
			const vars = typeof fallbackOrVars === "string" ? explicitVars : fallbackOrVars;
			if (vars === undefined) {
				return text;
			}
			return Object.entries(vars).reduce(
				(acc, [name, value]) => acc.replace(new RegExp(`{{${name}}}`, "g"), String(value)),
				text,
			);
		},
		i18n: { language: "en" },
	}),
}));

const { generatedMock } = vi.hoisted(() => ({
	generatedMock: {
		getNodeSettingsOptions: vi.fn(),
		getNodeSettingsQueryKey: vi.fn(() => ["getNodeSettings"]),
		saveNodeSettingsMutation: vi.fn(),
		saveFn: vi.fn(),
		// Installed-models query feeding the speculative draft-model picker.
		listLocalModelsOptions: vi.fn(),
		// Saved graph workflows feeding the intent-router picker.
		listGraphWorkflowDefinitionsOptions: vi.fn(() => ({
			queryKey: fakeQueryKey("listGraphWorkflowDefinitions"),
			queryFn: async () => ({ definitions: [] }),
		})),
		// Local-runtime cards (llama.cpp + HF token) relocated from the model-fit advisor.
		ensureLlamaCppBinaryMutation: vi.fn(),
		getHfTokenStatusOptions: vi.fn(),
		setHfTokenMutation: vi.fn(),
		// llama.cpp runtime card: read-only status query + ensure + update mutations. The card owns its own data layer;
		// the page only mounts it. `getLlamaCppRuntimeOptions` returns the queryKey + queryFn for both the mount read and
		// the refresh-fetch / cache-seed path (the queryKey field is read by `useRefreshLlamaCppRuntime`).
		getLlamaCppRuntimeOptions: vi.fn(),
		getLlamaCppSourceBuildStatusOptions: vi.fn(),
		updateLlamaCppRuntimeMutation: vi.fn(),
		ensureFn: vi.fn(),
		setTokenFn: vi.fn(),
		updateRuntimeFn: vi.fn(),
		// One-click recommended-reranker download mutation.
		downloadRecommendedRerankerMutation: vi.fn(),
		downloadRerankerFn: vi.fn(),
		// One-click recommended-embedding download mutation.
		downloadRecommendedEmbeddingMutation: vi.fn(),
		downloadEmbeddingFn: vi.fn(),
		// The capability probes a feature-switch save invalidates. The development one is also READ by the Sandbox section
		// for the workloads the high profile would refuse.
		getDevelopmentCapabilityOptions: vi.fn(),
		getDevelopmentCapabilityQueryKey: vi.fn(() => ["getDevelopmentCapability"]),
		getGraphWorkflowCapabilityQueryKey: vi.fn(() => ["getGraphWorkflowCapability"]),
		getWorkSessionCapabilityQueryKey: vi.fn(() => ["getWorkSessionCapability"]),
		getTranscriptionRuntimeStatusQueryKey: vi.fn(() => ["getTranscriptionRuntimeStatus"]),
		getDefaultAssistantToolOfferQueryKey: vi.fn(() => fakeQueryKey("getDefaultAssistantToolOffer")),
		getToolCatalogQueryKey: vi.fn(() => fakeQueryKey("getToolCatalog")),
	},
}));

// Centralizes the `_id` discriminator literal (which trips biome's naming-convention rule) in one suppressed spot.
function fakeQueryKey(operationId: string): unknown {
	return [{ _id: operationId }];
}

// The effective tool-capable list only feeds the client mirror of the AgentHome rule; unknown (undefined) reads as satisfied.
vi.mock("@/features/node-settings/queries/useEffectiveToolCapableModels", () => ({
	useEffectiveToolCapableModels: () => undefined,
}));

vi.mock("@/core/api/generated/@tanstack/react-query.gen", () => ({
	getNodeSettingsOptions: generatedMock.getNodeSettingsOptions,
	getNodeSettingsQueryKey: generatedMock.getNodeSettingsQueryKey,
	saveNodeSettingsMutation: generatedMock.saveNodeSettingsMutation,
	listLocalModelsOptions: generatedMock.listLocalModelsOptions,
	listGraphWorkflowDefinitionsOptions: generatedMock.listGraphWorkflowDefinitionsOptions,
	ensureLlamaCppBinaryMutation: generatedMock.ensureLlamaCppBinaryMutation,
	getHfTokenStatusOptions: generatedMock.getHfTokenStatusOptions,
	setHfTokenMutation: generatedMock.setHfTokenMutation,
	getLlamaCppRuntimeOptions: generatedMock.getLlamaCppRuntimeOptions,
	getLlamaCppSourceBuildStatusOptions: generatedMock.getLlamaCppSourceBuildStatusOptions,
	updateLlamaCppRuntimeMutation: generatedMock.updateLlamaCppRuntimeMutation,
	downloadRecommendedRerankerMutation: generatedMock.downloadRecommendedRerankerMutation,
	downloadRecommendedEmbeddingMutation: generatedMock.downloadRecommendedEmbeddingMutation,
	getDevelopmentCapabilityOptions: generatedMock.getDevelopmentCapabilityOptions,
	getDevelopmentCapabilityQueryKey: generatedMock.getDevelopmentCapabilityQueryKey,
	getGraphWorkflowCapabilityQueryKey: generatedMock.getGraphWorkflowCapabilityQueryKey,
	getWorkSessionCapabilityQueryKey: generatedMock.getWorkSessionCapabilityQueryKey,
	getTranscriptionRuntimeStatusQueryKey: generatedMock.getTranscriptionRuntimeStatusQueryKey,
	getDefaultAssistantToolOfferQueryKey: generatedMock.getDefaultAssistantToolOfferQueryKey,
	getToolCatalogQueryKey: generatedMock.getToolCatalogQueryKey,
}));

// The recommended-reranker download progress reuses the shared GgufDownload feed (SignalR hub + cancel mutation).
// Stub it so these page tests stay isolated and never open a real hub connection; the reranker download flow has its
// own dedicated test in NodeSettingsFieldsCard.test.tsx.
vi.mock("@/core/model-downloads/queries/useGgufDownload", () => ({
	useActiveGgufDownloads: () => new Map(),
	useCancelGgufDownload: () => ({ mutate: vi.fn(), isPending: false, variables: undefined }),
}));

// Toast is the mutation-result surface for the reranker download states — spy on it to assert already-installed vs.
// download-started notices.
vi.mock("@/core/ui/notifications/Toast", () => ({ toast: toastMock }));

// The source build card owns its own data layer (source-build SDK endpoints + a SignalR hub) and has its own dedicated
// test; stub it to null here so these page tests stay isolated to the settings/runtime/HF-token composition.
vi.mock("@/features/node-settings/components/SourceBuildCard", () => ({
	SourceBuildCard: () => null,
}));

// The MCP server-key panel owns its own data layer (the inbound-credential SDK endpoints) and has its own dedicated
// test; stub it to null here, matching the source-build cards above, so these page tests stay isolated.
vi.mock("@/features/node-settings/components/McpServerKeyPanel", () => ({
	McpServerKeyPanel: () => <div data-testid="mcp-server-key-panel" />,
}));

// The sessions card owns its own data layer and has its own dedicated test.
vi.mock("@/features/node-settings/components/NodeSessionsCard", () => ({
	NodeSessionsCard: () => null,
}));

// The local-model-proxy key panel owns its own data layer (the inbound-credential SDK endpoints) and has its own
// dedicated test; stub it to null here, matching the MCP server-key panel above, so these page tests stay isolated.
vi.mock("@/features/node-settings/components/LocalModelProxyKeyPanel", () => ({
	LocalModelProxyKeyPanel: () => <div data-testid="local-model-proxy-key-panel" />,
}));

vi.mock("@/features/node-settings/components/McpWorkspaceAllowlistPanel", () => ({
	McpWorkspaceAllowlistPanel: () => <div data-testid="mcp-workspace-allowlist-panel" />,
}));

vi.mock("@/features/node-settings/components/ImageRuntimeSourceBuildCard", () => ({
	ImageRuntimeSourceBuildCard: () => null,
}));

vi.mock("@/features/node-settings/components/WhisperRuntimeSourceBuildCard", () => ({
	WhisperRuntimeSourceBuildCard: () => null,
}));

vi.mock("@/features/node-settings/components/ManagedPythonCard", () => ({
	ManagedPythonCard: () => null,
}));

vi.mock("@/features/node-settings/components/RuntimeCard", () => ({
	RuntimeCards: () => null,
}));

// The runtime card renders a TanStack Router <Link> (eject-first notice) and the change-password card calls
// useNavigate (a successful change is a sign-out that routes to /login). Stub both so the page mounts without a
// RouterProvider OR loading the generated route tree (which eval-fails outside a real router).
// The unsaved-changes guard's `useBlocker` is recorded, not run: the test reads the predicate the page armed it with
// and can report a transition as blocked, which is what makes the real guard hook open its confirm.
interface BlockerOptions {
	readonly shouldBlockFn: (args: { current: { pathname: string }; next: { pathname: string } }) => boolean;
	readonly disabled?: boolean;
}

const { blocker } = vi.hoisted(() => ({
	blocker: {
		status: "idle" as "idle" | "blocked",
		proceed: vi.fn(),
		reset: vi.fn(),
		options: vi.fn((_options: BlockerOptions) => undefined),
	},
}));

vi.mock("@tanstack/react-router", () => ({
	Link: ({ children, to, ...props }: { children: ReactNode; to: string; [key: string]: unknown }) => (
		<a href={to} {...props}>
			{children}
		</a>
	),
	useNavigate: () => vi.fn(),
	useBlocker: (options: BlockerOptions) => {
		blocker.options(options);
		return { status: blocker.status, proceed: blocker.proceed, reset: blocker.reset };
	},
}));

/** Whether the guard the page most recently armed would block a move from Node Settings to `nextPathname`. */
function guardBlocks(nextPathname: string): boolean {
	const options = blocker.options.mock.calls.at(-1)?.[0];
	if (options === undefined) {
		throw new Error("the page never armed the navigation guard");
	}
	return (
		options.disabled !== true &&
		options.shouldBlockFn({ current: { pathname: "/node-settings" }, next: { pathname: nextPathname } })
	);
}

import { useDeveloperModeStore } from "@/core/dev-tools/stores/DeveloperModeStore";
import { useGgufBrowseStore } from "@/core/model-downloads/stores/GgufBrowseStore";
import { useThemeStore } from "@/core/theme/stores/ThemeStore";
import type { NodeSettingsSectionId } from "@/features/node-settings/models/NodeSettingsSections";
import { NodeSettings } from "@/features/node-settings/pages/NodeSettings";
import { useHfTokenStore } from "@/features/node-settings/stores/HfTokenStore";
import { installJsdomEnvironmentMocks, testMantineTheme } from "@/test/MantineTestRender";

// The route owns `?section=`; this harness stands in for it so a test can start in a section and follow the page's
// own navigation. Returns the client so a test can drive a BACKGROUND refetch (an invalidation), which is a different
// contract from the operator clicking Reset.
const sectionChanges = vi.fn();

function Harness({ initialSection }: { readonly initialSection: NodeSettingsSectionId }) {
	const [section, setSection] = useState<NodeSettingsSectionId>(initialSection);
	return (
		<NodeSettings
			section={section}
			onSectionChange={(next) => {
				sectionChanges(next);
				setSection(next);
			}}
			updateChannelSelector={<div data-testid="update-channel-slot" />}
			sandboxIsolationPanel={<div data-testid="sandbox-isolation-slot" />}
		/>
	);
}

function renderPage(section: NodeSettingsSectionId = "chat", cachedSettings?: unknown): QueryClient {
	const queryClient = new QueryClient({
		defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
	});
	// A pre-populated cache is the real mount shape after any earlier visit: the page paints the cached response and
	// the mount refetch supersedes it.
	if (cachedSettings !== undefined) {
		queryClient.setQueryData(["getNodeSettings"], cachedSettings);
	}

	const wrapper = ({ children }: { children: ReactNode }) => (
		<QueryClientProvider client={queryClient}>
			<MantineProvider env="test" theme={testMantineTheme}>
				{children}
			</MantineProvider>
		</QueryClientProvider>
	);

	render(<Harness initialSection={section} />, { wrapper });
	return queryClient;
}

function openSection(section: NodeSettingsSectionId): void {
	fireEvent.click(screen.getByTestId(`node-settings-section-${section}`));
}

function clickSwitch(testId: string): void {
	const toggle = screen.getByTestId(testId);
	fireEvent.click(toggle.querySelector("input[type='checkbox']") ?? toggle);
}

function saveBarStatus(): string {
	return screen.getByTestId("node-settings-save-bar-status").textContent ?? "";
}

describe("NodeSettings (generated hey-api data layer)", () => {
	// Cleared BEFORE each test, not after: the global `afterEach(cleanup)` in `src/test/Cleanup.ts` runs after this
	// file's own hooks (Vitest stacks them), so clearing there would drop the unmount's calls into the next test.
	beforeEach(() => {
		vi.clearAllMocks();
		blocker.status = "idle";
		installJsdomEnvironmentMocks();
		useThemeStore.setState({ accentColor: null });
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => settingsResponse,
		});
		generatedMock.saveFn.mockResolvedValue(settingsResponse as SaveNodeSettingsResponse);
		generatedMock.saveNodeSettingsMutation.mockReturnValue({ mutationFn: generatedMock.saveFn });
		generatedMock.getDevelopmentCapabilityOptions.mockReturnValue({
			queryKey: ["getDevelopmentCapability"],
			queryFn: async () => ({ highProfileRefusals: [] }),
		});
		// The draft-model picker's installed-models query resolves to an empty list by default (no draft models offered).
		generatedMock.listLocalModelsOptions.mockReturnValue({
			queryKey: fakeQueryKey("listLocalModels"),
			queryFn: async () => ({ items: [] }),
		});
		generatedMock.getLlamaCppSourceBuildStatusOptions.mockReturnValue({
			queryKey: fakeQueryKey("getLlamaCppSourceBuildStatus"),
			queryFn: async () => ({ phase: "Idle", isRunning: false, terminal: false, logLines: [], currentBuild: null }),
		});

		// Local-runtime card defaults. The HF token status returns "no token".
		generatedMock.getHfTokenStatusOptions.mockReturnValue({
			queryKey: fakeQueryKey("getHfTokenStatus"),
			queryFn: async () => ({ hasToken: false }),
		});
		generatedMock.ensureFn.mockResolvedValue({ version: "b1234", variant: "cpu" });
		generatedMock.ensureLlamaCppBinaryMutation.mockReturnValue({ mutationFn: generatedMock.ensureFn });
		generatedMock.setTokenFn.mockResolvedValue({});
		generatedMock.setHfTokenMutation.mockReturnValue({ mutationFn: generatedMock.setTokenFn });
		// Runtime card: a read-only status query (safe on mount) and an update mutation. Default = up to date, nothing
		// running. `getLlamaCppRuntimeOptions` is called both with no args (mount + cache-seed key) and with
		// `{ query: { refresh: true } }` (manual recheck) — return the same shape for either call.
		generatedMock.getLlamaCppRuntimeOptions.mockReturnValue({
			queryKey: fakeQueryKey("getLlamaCppRuntime"),
			queryFn: async () => ({
				installed: { tag: "b1000", variant: "cpu", asset: "asset.tar.gz", installedAtUtc: 0 },
				recommendedTag: "b1000",
				upstreamLatestTag: null,
				updateAvailable: false,
				isOffline: false,
				runningProcessCount: 0,
			}),
		});
		generatedMock.updateRuntimeFn.mockResolvedValue({ version: "b1000", variant: "cpu" });
		generatedMock.updateLlamaCppRuntimeMutation.mockReturnValue({ mutationFn: generatedMock.updateRuntimeFn });
		// Recommended-reranker download: default resolves to a fresh start (not installed, not already in flight).
		generatedMock.downloadRerankerFn.mockResolvedValue({
			modelName: "bge-reranker-v2-m3",
			repoId: "BAAI/bge-reranker-v2-m3",
			quant: "Q4_K_M",
			alreadyInstalled: false,
			alreadyInFlight: false,
		});
		generatedMock.downloadRecommendedRerankerMutation.mockReturnValue({ mutationFn: generatedMock.downloadRerankerFn });
		// Recommended-embedding download: default resolves to a fresh start (not installed, not already in flight).
		generatedMock.downloadEmbeddingFn.mockResolvedValue({
			modelName: "nomic-embed-text-v1.5",
			repoId: "nomic-ai/nomic-embed-text-v1.5-GGUF",
			quant: "Q4_K_M",
			alreadyInstalled: false,
			alreadyInFlight: false,
		});
		generatedMock.downloadRecommendedEmbeddingMutation.mockReturnValue({ mutationFn: generatedMock.downloadEmbeddingFn });
		// The HF token draft lives in a store that survives a remount — reset it so each test starts blank.
		useHfTokenStore.setState({ tokenDraft: "" });
		// Developer mode persists in a store across tests — reset to off so dev-gating tests start from a known state.
		useDeveloperModeStore.setState({ developerMode: false });
		// The GGUF in-flight set is a shared session store; reset it so a reranker-download test starts with none.
		useGgufBrowseStore.setState({ inFlightDownloads: [] });
	});

	it("mounts workspace access directly below the inbound MCP key panel", () => {
		renderPage("integrations");

		const keyPanel = screen.getByTestId("mcp-server-key-panel");
		const workspacePanel = screen.getByTestId("mcp-workspace-allowlist-panel");
		expect(keyPanel.compareDocumentPosition(workspacePanel) & Node.DOCUMENT_POSITION_FOLLOWING).not.toBe(0);
		expect(screen.getByTestId("node-settings-integration-links")).toBeTruthy();
	});

	afterEach(() => {
		// The developer-mode test writes `xe-developer-mode`, and localStorage is one jsdom object shared by the whole
		// file: left behind, it decides for every later test whether the developer-only cards mount.
		localStorage.clear();
	});

	// Both draft-seeding contracts share one server: the first response is what the operator sees, every later one
	// differs so a re-seed is unmistakable.
	function mockSecondLoadDiffers(): void {
		let fetches = 0;
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => {
				fetches += 1;
				return fetches === 1
					? settingsResponse
					: {
							...settingsResponse,
							minMessageRequestTimeoutSeconds: 7,
							maxMessageRequestTimeoutSeconds: 900,
							llamaMaxLoadedProcesses: 9,
						};
			},
		});
	}

	// Regression: the editable draft used to be re-seeded by an effect on every `settings` identity, so any
	// background refetch (window focus, the post-save invalidation) silently replaced whatever the operator had typed
	// with the server's values. The draft also has to survive moving between sections.
	it("keeps in-progress edits across sections when a background refetch returns different server values", async () => {
		mockSecondLoadDiffers();

		const queryClient = renderPage("runtime");
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());
		const maxProcesses = (await screen.findByTestId("node-settings-llama-max-processes")) as HTMLInputElement;
		await waitFor(() => expect(maxProcesses.value).toBe("3"));
		fireEvent.change(maxProcesses, { target: { value: "5" } });

		openSection("chat");
		const timeout = (await screen.findByLabelText(/Maximum message request timeout/)) as HTMLInputElement;
		fireEvent.change(timeout, { target: { value: "700" } });

		await queryClient.invalidateQueries({ queryKey: ["getNodeSettings"] });

		// The allowed-range description is rendered straight off the query data, so it only reads 7 once the second
		// response has actually landed in React — which is the moment the old effect would have clobbered the draft.
		await waitFor(() => expect(screen.getByText(/Allowed range: 7–3600 seconds\./)).toBeTruthy());
		// The NumberInput renders its suffix inside the value.
		expect(timeout.value).toBe("700 seconds");

		openSection("runtime");
		expect((screen.getByTestId("node-settings-llama-max-processes") as HTMLInputElement).value).toBe("5");
	});

	// Seeding only on the first load was wrong the other way round: mounting against a cached response latched the
	// draft to the CACHE, so the mount refetch's fresher values never landed and a Save wrote the stale ones back.
	// Turning execution previews on widens what sandboxed code may run under, so the save asks first and names the residual
	// risk; declining sends nothing and keeps the draft, accepting saves the switch with everything else.
	it("confirms before saving execution previews turned on, and saves nothing when declined", async () => {
		renderPage("sandbox");
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());

		confirmMock.mockResolvedValueOnce(false);
		clickSwitch("node-settings-feature-execution-previews");
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() => expect(confirmMock).toHaveBeenCalledTimes(1));
		expect(String(confirmMock.mock.calls[0]?.[0]?.description)).toContain("no CPU, memory or process-count limit");
		expect(String(confirmMock.mock.calls[0]?.[0]?.description)).toContain("read what is on your screen");
		expect(generatedMock.saveFn).not.toHaveBeenCalled();

		confirmMock.mockResolvedValueOnce(true);
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { executionPreviewsEnabled: true, maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
		expect(confirmMock).toHaveBeenCalledTimes(2);
	});

	it("saves execution previews turned off without asking", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, executionPreviewsEnabled: true }),
		});
		renderPage("sandbox");
		await waitFor(() =>
			expect((screen.getByTestId("node-settings-feature-execution-previews") as HTMLInputElement).checked).toBe(true),
		);

		clickSwitch("node-settings-feature-execution-previews");
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { executionPreviewsEnabled: false, maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
		expect(confirmMock).not.toHaveBeenCalled();
	});

	// The previews switch moved out of the Features card: it sits beside the profile it shares a subject with, and the
	// section also mounts the isolation table the route supplies.
	it("edits execution previews in the Sandbox section, not on the Features card", async () => {
		renderPage("general");
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());
		expect(screen.getByTestId("node-settings-features-card")).toBeTruthy();
		expect(screen.queryByTestId("node-settings-feature-execution-previews")).toBeNull();

		openSection("sandbox");
		expect(screen.getByTestId("node-settings-feature-execution-previews")).toBeTruthy();
		expect(screen.getByTestId("node-settings-sandbox-profile-card")).toBeTruthy();
		expect(screen.getByTestId("sandbox-isolation-slot")).toBeTruthy();
	});

	it("confirms before lowering the sandbox profile and invalidates the capability once saved", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, sandboxSecurityProfile: "high" }),
		});
		generatedMock.saveFn.mockResolvedValue({ ...settingsResponse, sandboxSecurityProfile: "low" });
		const queryClient = renderPage("sandbox");
		const invalidate = vi.spyOn(queryClient, "invalidateQueries");
		await waitFor(() =>
			expect(screen.getByTestId("node-settings-sandbox-profile-effective").textContent).toBe("Effective profile: High"),
		);

		confirmMock.mockResolvedValueOnce(false);
		fireEvent.click(screen.getByTestId("node-settings-sandbox-profile-low-card"));
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() => expect(confirmMock).toHaveBeenCalledTimes(1));
		expect(String(confirmMock.mock.calls[0]?.[0]?.title)).toBe("Lower the sandbox security profile?");
		expect(generatedMock.saveFn).not.toHaveBeenCalled();

		confirmMock.mockResolvedValueOnce(true);
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { sandboxSecurityProfile: "low", maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
		await waitFor(() => expect(invalidate).toHaveBeenCalledWith({ queryKey: ["getDevelopmentCapability"] }));
	});

	it("raises the sandbox profile without asking", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, sandboxSecurityProfile: "low" }),
		});
		renderPage("sandbox");
		await waitFor(() =>
			expect(screen.getByTestId("node-settings-sandbox-profile-effective").textContent).toBe("Effective profile: Low"),
		);

		fireEvent.click(screen.getByTestId("node-settings-sandbox-profile-high-card"));
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { sandboxSecurityProfile: "high", maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
		expect(confirmMock).not.toHaveBeenCalled();
	});

	it("lists the workloads high would refuse only while the draft is high", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, sandboxSecurityProfile: "low" }),
		});
		generatedMock.getDevelopmentCapabilityOptions.mockReturnValue({
			queryKey: ["getDevelopmentCapability"],
			queryFn: async () => ({ highProfileRefusals: ["run_python"] }),
		});
		renderPage("sandbox");
		await waitFor(() =>
			expect(screen.getByTestId("node-settings-sandbox-profile-effective").textContent).toBe("Effective profile: Low"),
		);
		expect(screen.queryByTestId("node-settings-sandbox-profile-refusals")).toBeNull();

		fireEvent.click(screen.getByTestId("node-settings-sandbox-profile-high-card"));

		const refusals = await screen.findByTestId("node-settings-sandbox-profile-refusals");
		expect(refusals.textContent).toContain("These workloads will refuse on this host:");
		expect(refusals.textContent).toContain("run_python");
	});

	it("adopts a fresher server state on mount over a stale cache while the draft is untouched", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, maxMessageRequestTimeoutSeconds: 900, llamaMaxLoadedProcesses: 9 }),
		});

		renderPage("chat", { ...settingsResponse, maxMessageRequestTimeoutSeconds: 120, llamaMaxLoadedProcesses: 2 });

		const timeout = (await screen.findByLabelText(/Maximum message request timeout/)) as HTMLInputElement;
		await waitFor(() => expect(timeout.value).toBe("900 seconds"));

		clickSwitch("node-settings-enable-tools");
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		// The stale 120 would have ridden the body here, overwriting the newer server value.
		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { enableTools: false, maxMessageRequestTimeoutSeconds: 900 },
			}),
		);
	});

	// The other half of the same contract: Reset is the operator asking for the server's values, so it is the one
	// refetch that DOES discard the draft.
	it("replaces the draft with the server's values when the operator clicks Reset", async () => {
		mockSecondLoadDiffers();

		renderPage("chat");
		await screen.findByDisplayValue(/600/);

		const timeout = screen.getByLabelText(/Maximum message request timeout/) as HTMLInputElement;
		fireEvent.change(timeout, { target: { value: "700" } });

		fireEvent.click(screen.getByTestId("node-settings-reset-button"));

		await waitFor(() => expect(timeout.value).toBe("900 seconds"));
		expect(saveBarStatus()).toBe("No unsaved changes");
		openSection("runtime");
		expect((screen.getByTestId("node-settings-llama-max-processes") as HTMLInputElement).value).toBe("9");
	});

	it("loads settings through the generated query options", async () => {
		renderPage("chat");

		expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled();
		expect(await screen.findByDisplayValue(/600/)).toBeTruthy();
	});

	it("asks before leaving the page with unsaved edits, and keeps them on Keep editing", async () => {
		renderPage("chat");
		await screen.findByDisplayValue(/600/);
		expect(guardBlocks("/chat")).toBe(false);

		fireEvent.change(screen.getByLabelText(/Maximum message request timeout/), { target: { value: "610" } });
		expect(guardBlocks("/chat")).toBe(true);

		// The router reports the departure as blocked; the guard must put the discard question to the operator.
		confirmMock.mockResolvedValueOnce(false);
		blocker.status = "blocked";
		fireEvent.change(screen.getByLabelText(/Maximum message request timeout/), { target: { value: "611" } });

		await waitFor(() => expect(confirmMock).toHaveBeenCalledTimes(1));
		expect(confirmMock.mock.calls[0]?.[0]?.title).toBe("Discard unsaved changes?");
		await waitFor(() => expect(blocker.reset).toHaveBeenCalledTimes(1));
		expect(blocker.proceed).not.toHaveBeenCalled();
	});

	it("does not treat a section switch with unsaved edits as leaving the page", async () => {
		renderPage("chat");
		await screen.findByDisplayValue(/600/);
		fireEvent.change(screen.getByLabelText(/Maximum message request timeout/), { target: { value: "610" } });

		openSection("runtime");

		expect(sectionChanges).toHaveBeenCalledWith("runtime");
		// Sections are a search param on the same route: the guard lets that move through and asks nothing.
		expect(guardBlocks("/node-settings")).toBe(false);
		expect(guardBlocks("/chat")).toBe(true);
		expect(confirmMock).not.toHaveBeenCalled();
	});

	it("saves an edited timeout through the generated mutation", async () => {
		renderPage("chat");
		await screen.findByDisplayValue(/600/);

		fireEvent.change(screen.getByLabelText(/Maximum message request timeout/), { target: { value: "610" } });
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() => {
			// TanStack passes a second context arg to mutationFn; assert only the request variables.
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { maxMessageRequestTimeoutSeconds: 610 },
			});
		});
	});

	// The save bar: one save point, counts from the same diff as the save body, Save disabled while nothing changed.
	it("counts unsaved and restart-gated changes in the save bar and disables Save while clean", async () => {
		renderPage("runtime");
		const maxProcesses = (await screen.findByTestId("node-settings-llama-max-processes")) as HTMLInputElement;
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());

		expect(saveBarStatus()).toBe("No unsaved changes");
		expect((screen.getByTestId("node-settings-save-button") as HTMLButtonElement).disabled).toBe(true);
		expect(screen.getByTestId("node-settings-save-bar-status").getAttribute("role")).toBe("status");

		// llamaReadinessTimeoutCapSeconds is restart-gated; llamaMaxLoadedProcesses and enableTools apply on save.
		fireEvent.change(maxProcesses, { target: { value: "5" } });
		fireEvent.change(screen.getByTestId("node-settings-llama-readiness-cap"), { target: { value: "300" } });
		openSection("chat");
		clickSwitch("node-settings-enable-tools");

		expect(saveBarStatus()).toBe("3 unsaved changes · 1 need a restart");
		expect((screen.getByTestId("node-settings-save-button") as HTMLButtonElement).disabled).toBe(false);
		// Each section with an edit carries its own count in the nav.
		expect(screen.getByTestId("node-settings-section-runtime").textContent).toContain("2");

		// One Save sends them all, wherever they were edited.
		fireEvent.click(screen.getByTestId("node-settings-save-button"));
		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: {
					llamaMaxLoadedProcesses: 5,
					llamaReadinessTimeoutCapSeconds: 300,
					enableTools: false,
					maxMessageRequestTimeoutSeconds: 600,
				},
			}),
		);
		// A single save point: the old second Save button is gone.
		expect(screen.queryByTestId("node-settings-fields-save-button")).toBeNull();
	});

	// 5.2: Mantine clamps on blur by default, which replaced an out-of-range entry with the bound before the save-time
	// range check could name it. The entry must stay as typed, be flagged, and block the save.
	it("keeps an out-of-range field entry as typed, flags it and blocks the save", async () => {
		renderPage("runtime");
		const maxProcesses = (await screen.findByTestId("node-settings-llama-max-processes")) as HTMLInputElement;
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());

		fireEvent.change(maxProcesses, { target: { value: "17" } });
		fireEvent.blur(maxProcesses);
		expect(maxProcesses.value).toBe("17");

		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() => expect(maxProcesses.getAttribute("aria-invalid")).toBe("true"));
		expect(generatedMock.saveFn).not.toHaveBeenCalled();
	});

	// One save outcome, one toast: the corrected save replaces the validation error instead of stacking beside it.
	it("shows the validation error and the later saved notice under one toast id", async () => {
		renderPage("runtime");
		const maxProcesses = (await screen.findByTestId("node-settings-llama-max-processes")) as HTMLInputElement;
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());

		fireEvent.change(maxProcesses, { target: { value: "17" } });
		fireEvent.click(screen.getByTestId("node-settings-save-button"));
		await waitFor(() =>
			expect(toastMock.error).toHaveBeenCalledWith("Some settings are invalid. Fix the highlighted fields.", {
				id: "node-settings-save",
			}),
		);

		fireEvent.change(maxProcesses, { target: { value: "5" } });
		fireEvent.click(screen.getByTestId("node-settings-save-button"));
		await waitFor(() => expect(toastMock.success).toHaveBeenCalledWith(expect.any(String), { id: "node-settings-save" }));
		expect(toastMock.error).toHaveBeenCalledTimes(1);
	});

	it("keeps an out-of-range timeout as typed and shows its range error", async () => {
		renderPage("chat");
		await screen.findByDisplayValue(/600/);
		const timeout = screen.getByLabelText(/Maximum message request timeout/) as HTMLInputElement;

		fireEvent.change(timeout, { target: { value: "999999" } });
		fireEvent.blur(timeout);

		expect(timeout.value).toContain("999999");
		expect(timeout.getAttribute("aria-invalid")).toBe("true");
		fireEvent.click(screen.getByTestId("node-settings-save-button"));
		expect(generatedMock.saveFn).not.toHaveBeenCalled();
	});

	it("badges restart-gated fields in place of the old hint text", async () => {
		renderPage("runtime");

		expect(await screen.findByTestId("node-settings-restart-badge-llamaReadinessTimeoutCapSeconds")).toBeTruthy();
		// The process cap applies on save, so the node does not gate it.
		expect(screen.queryByTestId("node-settings-restart-badge-llamaMaxLoadedProcesses")).toBeNull();
		expect(screen.queryByTestId("node-settings-restart-badge-keepModelWarmEnabled")).toBeNull();
	});

	// Section navigation: a landmark with aria-current, driven through the route's search param.
	it("switches sections through the nav, marks the active one and reports it to the route", async () => {
		renderPage("general");

		const nav = screen.getByRole("navigation", { name: "Settings sections" });
		expect(within(nav).getByTestId("node-settings-section-general").getAttribute("aria-current")).toBe("page");
		expect(screen.getByTestId("node-settings-section-content-general")).toBeTruthy();

		openSection("knowledge");

		expect(sectionChanges).toHaveBeenCalledWith("knowledge");
		expect(screen.getByTestId("node-settings-section-knowledge").getAttribute("aria-current")).toBe("page");
		expect(screen.getByTestId("node-settings-section-general").getAttribute("aria-current")).toBeNull();
		expect(await screen.findByTestId("node-settings-web-access-card")).toBeTruthy();
	});

	it("lists only the everyday sections in Simple mode until advanced sections are shown", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, uiMode: "simple" }),
		});

		renderPage("general");

		const toggle = await screen.findByTestId("node-settings-advanced-sections-toggle");
		for (const everyday of ["general", "chat", "models", "knowledge", "voice", "privacy"]) {
			expect(screen.getByTestId(`node-settings-section-${everyday}`)).toBeTruthy();
		}
		for (const advanced of ["runtime", "runtimes", "integrations", "workspaces", "usage"]) {
			expect(screen.queryByTestId(`node-settings-section-${advanced}`)).toBeNull();
		}

		fireEvent.click(toggle);

		expect(screen.getByTestId("node-settings-section-runtime")).toBeTruthy();
		expect(screen.getByTestId("node-settings-section-usage")).toBeTruthy();
	});

	it("keeps a linked advanced section reachable in Simple mode", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, uiMode: "simple" }),
		});

		renderPage("usage");

		await screen.findByTestId("node-settings-advanced-sections-toggle");
		expect(screen.getByTestId("node-settings-section-usage").getAttribute("aria-current")).toBe("page");
		expect(screen.getByTestId("node-settings-usage-rates-card")).toBeTruthy();
		expect(screen.queryByTestId("node-settings-section-runtime")).toBeNull();
	});

	// The interface mode and the node voice fields are draft fields — no instant PUT.
	it("saves the interface mode through the save bar and seeds the shared query the nav reads", async () => {
		// A server that keeps what it was sent, so the post-save refetch agrees with the seeded cache.
		let storedMode = "advanced";
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, uiMode: storedMode }),
		});
		generatedMock.saveFn.mockImplementation(async ({ body }: { body: { uiMode?: string } }) => {
			storedMode = body.uiMode ?? storedMode;
			return { ...settingsResponse, uiMode: storedMode } as SaveNodeSettingsResponse;
		});

		const queryClient = renderPage("general");
		await waitFor(() => expect((screen.getByRole("radio", { name: "Advanced" }) as HTMLInputElement).checked).toBe(true));

		fireEvent.click(screen.getByRole("radio", { name: "Simple" }));

		expect(generatedMock.saveFn).not.toHaveBeenCalled();
		// This file's i18n stub renders the `_other` default for every count.
		expect(saveBarStatus()).toBe("1 unsaved changes");

		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { uiMode: "simple", maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
		await waitFor(() => expect((queryClient.getQueryData(["getNodeSettings"]) as { uiMode?: string }).uiMode).toBe("simple"));
	});

	it("saves the node voice gate through the save bar instead of an instant write", async () => {
		renderPage("voice");

		const gate = (await screen.findByTestId("voice-settings-node-gate-switch")) as HTMLInputElement;
		await waitFor(() => expect(gate.disabled).toBe(false));
		fireEvent.click(gate);

		expect(generatedMock.saveFn).not.toHaveBeenCalled();
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { voiceFeatureEnabled: true, maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
	});

	it("groups the per-browser preferences in General and labels them as this browser only", () => {
		renderPage("general");

		const card = screen.getByTestId("node-settings-browser-preferences-card");
		expect(within(card).getByTestId("developer-mode-switch")).toBeTruthy();
		expect(within(card).getByTestId("node-settings-browser-only-badge").textContent).toBe("This browser only");
		expect(screen.getByTestId("node-settings-ui-mode-card")).toBeTruthy();
	});

	it("puts the colour scheme and accent colour controls in the this-browser card", () => {
		renderPage("general");

		const card = screen.getByTestId("node-settings-browser-preferences-card");
		expect(within(card).getByTestId("node-settings-color-scheme-control")).toBeTruthy();
		expect(within(card).getByTestId("node-settings-accent-color-input")).toBeTruthy();
		expect(within(card).queryByTestId("node-settings-accent-color-reset")).toBeNull();
	});

	it("switches Mantine's colour scheme from the scheme control", () => {
		renderPage("general");

		fireEvent.click(within(screen.getByTestId("node-settings-color-scheme-control")).getByText("Dark"));

		expect(document.documentElement.getAttribute("data-mantine-color-scheme")).toBe("dark");
	});

	it("stores a complete accent hex, ignores partial input, and resets to the shipped default", () => {
		renderPage("general");
		const input = screen.getByTestId("node-settings-accent-color-input");

		fireEvent.change(input, { target: { value: "#1c7" } });
		expect(useThemeStore.getState().accentColor).toBeNull();

		fireEvent.change(input, { target: { value: "#1c7ed6" } });
		expect(useThemeStore.getState().accentColor).toBe("#1c7ed6");

		fireEvent.click(screen.getByTestId("node-settings-accent-color-reset"));
		expect(useThemeStore.getState().accentColor).toBeNull();
		expect(screen.queryByTestId("node-settings-accent-color-reset")).toBeNull();
	});

	// A key or conditional wrapper on the accent input would remount it on the first choice and again on reset, which
	// closes the picker mid-drag and drops focus mid-edit. A change event cannot see a remount; element identity can.
	it("keeps the same accent input mounted across the first choice and a reset", () => {
		renderPage("general");
		const input = screen.getByTestId("node-settings-accent-color-input");

		fireEvent.change(input, { target: { value: "#1c7ed6" } });
		expect(useThemeStore.getState().accentColor).toBe("#1c7ed6");
		expect(screen.getByTestId("node-settings-accent-color-input")).toBe(input);

		fireEvent.click(screen.getByTestId("node-settings-accent-color-reset"));
		expect(useThemeStore.getState().accentColor).toBeNull();
		expect(screen.getByTestId("node-settings-accent-color-input")).toBe(input);
		expect((input as HTMLInputElement).value).toBe("#de0a1b");
	});

	it("puts the route-supplied update-channel picker into Privacy & updates", () => {
		renderPage("privacy");

		expect(within(screen.getByTestId("node-settings-external-access-card")).getByTestId("update-channel-slot")).toBeTruthy();
	});

	// Action panels keep their own endpoints and sit in their sections, outside the save bar.
	it("renders the llama.cpp runtime card in Runtimes & builds", async () => {
		renderPage("runtimes");

		// The merged runtime card shows the installed tag + variant on mount (no operator click / version probe).
		expect(await screen.findByTestId("llamacpp-updater-card")).toBeTruthy();
		await waitFor(() => expect(screen.getByTestId("llamacpp-updater-installed").textContent).toContain("b1000"));
	});

	it("ensures the selected llama.cpp variant through the generated mutation", async () => {
		renderPage("runtimes");
		// The ensure control only renders once the runtime status has resolved.
		const ensureButton = await screen.findByTestId("llamacpp-updater-ensure-button");

		fireEvent.click(ensureButton);

		// The select defaults to "cpu" until the operator changes it.
		await waitFor(() => expect(generatedMock.ensureFn.mock.calls[0]?.[0]).toEqual({ body: { variant: "cpu" } }));
	});

	it("renders the HF token panel with a masked input and never the token value", async () => {
		generatedMock.getHfTokenStatusOptions.mockReturnValue({
			queryKey: fakeQueryKey("getHfTokenStatus"),
			queryFn: async () => ({ hasToken: true }),
		});

		renderPage("models");

		const input = (await screen.findByTestId("model-fit-hf-token-input")) as HTMLInputElement;
		// PasswordInput renders a type=password field — the value is masked, never plain text.
		expect(input.type).toBe("password");
		await waitFor(() => expect(screen.getByTestId("model-fit-hf-token-status").textContent).toContain("Token configured"));
	});

	it("saves the HF token draft through the generated mutation", async () => {
		useHfTokenStore.setState({ tokenDraft: "hf_secret" });

		renderPage("models");
		await screen.findByTestId("model-fit-hf-token-card");

		fireEvent.click(screen.getByTestId("model-fit-hf-token-save"));

		// An empty draft clears the token (null body); a non-empty draft is sent verbatim.
		await waitFor(() => expect(generatedMock.setTokenFn.mock.calls[0]?.[0]).toEqual({ body: { token: "hf_secret" } }));
	});

	// Developer-mode gating: the switch lives in General, the gated card in Chat & agents.
	it("hides developer-only fields when developer mode is off and reveals them when on", async () => {
		localStorage.setItem("xe-developer-mode", "false");
		useDeveloperModeStore.setState({ developerMode: false });
		renderPage("chat");
		await screen.findByTestId("node-settings-local-chat-card");

		expect(screen.getByTestId("node-settings-default-model")).toBeTruthy();
		expect(screen.queryByTestId("node-settings-advanced-card")).toBeNull();

		openSection("general");
		clickSwitch("developer-mode-switch");
		openSection("chat");
		await waitFor(() => expect(screen.getByTestId("node-settings-advanced-card")).toBeTruthy());
	});

	it("offers only installed llama.cpp chat models in the keep-warm picker", async () => {
		generatedMock.listLocalModelsOptions.mockReturnValue({
			queryKey: fakeQueryKey("listLocalModels"),
			queryFn: async () => ({
				items: [
					{
						modelName: "rt:llamacpp/llama-chat",
						provider: "engine",
						runtimeId: "llamacpp",
						artifactKey: "llama-chat",
						isSelected: false,
						kind: "Chat",
						detectedKind: "Chat",
						capabilities: [],
						isReasoningCapable: false,
						isToolCapable: false,
						isOverridden: false,
					},
					{
						modelName: "rt:vllm/vllm-chat",
						provider: "engine",
						runtimeId: "vllm",
						artifactKey: "vllm-chat",
						isSelected: false,
						kind: "Chat",
						detectedKind: "Chat",
						capabilities: [],
						isReasoningCapable: false,
						isToolCapable: false,
						isOverridden: false,
					},
					{
						modelName: "codex-chat",
						provider: "CodexOAuth",
						isSelected: false,
						kind: "Chat",
						detectedKind: "Chat",
						capabilities: [],
						isReasoningCapable: false,
						isToolCapable: false,
						isOverridden: false,
					},
					{
						modelName: "rt:llamacpp/llama-embedding",
						provider: "engine",
						runtimeId: "llamacpp",
						artifactKey: "llama-embedding",
						isSelected: false,
						kind: "Embedding",
						detectedKind: "Embedding",
						capabilities: [],
						isReasoningCapable: false,
						isToolCapable: false,
						isOverridden: false,
					},
				],
			}),
		});

		renderPage("runtime");
		const toggle = await screen.findByTestId("node-settings-keep-model-warm-enabled");
		fireEvent.click(toggle);
		const listbox = screen.getByRole("listbox", { name: "Model to keep warm", hidden: true });

		// Mantine keeps Select options mounted in a hidden portal until the dropdown opens; hidden-role queries let this
		// assert the actual option data without coupling the filter test to Popover positioning behavior in jsdom.
		// Labelled by artifact key: no picker shows the routing id's `rt:` scheme.
		expect(within(listbox).getByRole("option", { name: "llama-chat", hidden: true })).toBeTruthy();
		expect(within(listbox).queryByRole("option", { name: "vllm-chat", hidden: true })).toBeNull();
		expect(within(listbox).queryByRole("option", { name: "codex-chat", hidden: true })).toBeNull();
		expect(within(listbox).queryByRole("option", { name: "llama-embedding", hidden: true })).toBeNull();
	});

	it("preserves and flags a selected keep-warm model that is no longer installed", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({
				...settingsResponse,
				keepModelWarmEnabled: true,
				keepModelWarmModelName: "rt:llamacpp/deleted-model",
				keepModelWarmIntervalSeconds: 120,
				llamaMaxLoadedProcesses: 3,
				llamaIdleTimeToLiveSeconds: 900,
			}),
		});
		generatedMock.listLocalModelsOptions.mockReturnValue({
			queryKey: fakeQueryKey("listLocalModels"),
			queryFn: async () => ({ items: [] }),
		});

		renderPage("runtime");

		await waitFor(() => {
			const listbox = screen.getByRole("listbox", { name: "Model to keep warm", hidden: true });
			expect(within(listbox).getByRole("option", { name: "deleted-model (not installed)", hidden: true })).toBeTruthy();
		});
		expect(await screen.findByText("The selected model deleted-model is no longer installed.")).toBeTruthy();

		// An unrelated edit makes the draft saveable; the unavailable model still blocks the save.
		fireEvent.change(screen.getByTestId("node-settings-chat-cache-reuse"), { target: { value: "300" } });
		fireEvent.click(screen.getByTestId("node-settings-save-button"));
		expect(generatedMock.saveFn).not.toHaveBeenCalled();
	});

	// A bare key is a stale value the node flags: the page's re-select notice names it with its suggestion, the field adds
	// neither the llama.cpp-only marker nor the not-installed block, and an unrelated edit still saves.
	it("leaves a stale bare keep-warm key to the re-select notice and saves an unrelated edit", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({
				...settingsResponse,
				keepModelWarmEnabled: true,
				keepModelWarmModelName: "deleted-model",
				keepModelWarmIntervalSeconds: 120,
				llamaMaxLoadedProcesses: 3,
				llamaIdleTimeToLiveSeconds: 900,
				staleModelSettings: [
					{ field: "keepModelWarmModelName", value: "deleted-model", suggestion: "rt:llamacpp/deleted-model" },
				],
			}),
		});
		generatedMock.listLocalModelsOptions.mockReturnValue({
			queryKey: fakeQueryKey("listLocalModels"),
			queryFn: async () => ({ items: [] }),
		});

		renderPage("runtime");

		expect((await screen.findByTestId("node-settings-stale-model-keepModelWarmModelName")).textContent).toBe(
			"Model to keep warm: deleted-model can no longer be used. Re-select it, for example rt:llamacpp/deleted-model.",
		);
		// No field error of any kind: this suite's t() renders the llama.cpp-only marker as "Invalid value.".
		expect(screen.getByTestId("node-settings-keep-model-warm-model").getAttribute("aria-invalid")).not.toBe("true");
		expect(screen.queryByText("The selected model deleted-model is no longer installed.")).toBeNull();

		fireEvent.change(screen.getByTestId("node-settings-chat-cache-reuse"), { target: { value: "300" } });
		fireEvent.click(screen.getByTestId("node-settings-save-button"));
		await waitFor(() => expect(generatedMock.saveFn).toHaveBeenCalled());
	});

	it("flags a keep-warm model whose stored casing does not match the installed model id", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({
				...settingsResponse,
				keepModelWarmEnabled: true,
				keepModelWarmModelName: "rt:llamacpp/MODEL-A",
				keepModelWarmIntervalSeconds: 120,
				llamaMaxLoadedProcesses: 3,
				llamaIdleTimeToLiveSeconds: 900,
			}),
		});
		generatedMock.listLocalModelsOptions.mockReturnValue({
			queryKey: fakeQueryKey("listLocalModels"),
			queryFn: async () => ({
				items: [
					{
						modelName: "rt:llamacpp/model-a",
						provider: "engine",
						runtimeId: "llamacpp",
						artifactKey: "model-a",
						isSelected: false,
						kind: "Chat",
						detectedKind: "Chat",
						capabilities: [],
						isReasoningCapable: false,
						isToolCapable: false,
						isOverridden: false,
					},
				],
			}),
		});

		renderPage("runtime");

		expect(await screen.findByText("The selected model MODEL-A is no longer installed.")).toBeTruthy();
		const listbox = screen.getByRole("listbox", { name: "Model to keep warm", hidden: true });
		expect(within(listbox).getByRole("option", { name: "MODEL-A (not installed)", hidden: true })).toBeTruthy();
	});

	// The node flags stored model ids it can no longer route; the page names each field for re-selection and shows the
	// suggestion without applying it.
	it("marks every stale model setting for re-selection, with its suggestion when the node has one", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({
				...settingsResponse,
				defaultModelName: "org/Model-GGUF:Q4_K_M",
				staleModelSettings: [
					{ field: "defaultModelName", value: "org/Model-GGUF:Q4_K_M", suggestion: "rt:llamacpp/org/Model-GGUF:Q4_K_M" },
					{ field: "keepModelWarmModelName", value: "gone-model", suggestion: null },
				],
			}),
		});

		renderPage("chat");

		// This suite's t() returns the in-code default, which for a field label read by wire name is the wire name.
		expect((await screen.findByTestId("node-settings-stale-model-defaultModelName")).textContent).toBe(
			"defaultModelName: org/Model-GGUF:Q4_K_M can no longer be used. Re-select it, for example rt:llamacpp/org/Model-GGUF:Q4_K_M.",
		);
		expect(screen.getByTestId("node-settings-stale-model-keepModelWarmModelName").textContent).toBe(
			"Model to keep warm: gone-model can no longer be used. Re-select it.",
		);
		expect(screen.getByTestId("node-settings-default-model")).toHaveProperty("value", "org/Model-GGUF:Q4_K_M");
	});

	it("shows no re-select notice when nothing is stale", async () => {
		renderPage("chat");

		await screen.findByTestId("node-settings-default-model");
		expect(screen.queryByTestId("node-settings-stale-models")).toBeNull();
	});

	// Restart-gated knobs (seeded once at DI composition) must say so on save; live knobs must not.
	it("tells the operator a restart is needed when a restart-gated field changed", async () => {
		// Wait on a value only the RESPONSE can produce: the form renders seed defaults before the query resolves, and the
		// load-sync effect would otherwise land after the edit below and wipe it.
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, huggingFaceDefaultQuant: "Q4_K_M" }),
		});
		renderPage("models");
		await screen.findByDisplayValue("Q4_K_M");

		// huggingFaceDefaultQuant is seeded once into the HF options at composition.
		fireEvent.change(screen.getByTestId("node-settings-hf-default-quant"), { target: { value: "Q5_K_M" } });
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() => expect(generatedMock.saveFn).toHaveBeenCalled());
		await waitFor(() =>
			expect(toastMock.success).toHaveBeenCalledWith(
				"Node settings saved. Some changes wait for a node restart; the banner at the top lists them.",
				{ id: "node-settings-save" },
			),
		);
	});

	it("decides the restart notice from the save response, not from a list of its own", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, huggingFaceDefaultQuant: "Q4_K_M" }),
		});
		// A node that no longer reads the quant once answers the save with a gate that lacks it.
		generatedMock.saveFn.mockResolvedValue({ ...settingsResponse, restartRequiredFields: [] });
		renderPage("models");
		await screen.findByDisplayValue("Q4_K_M");

		fireEvent.change(screen.getByTestId("node-settings-hf-default-quant"), { target: { value: "Q5_K_M" } });
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() => expect(toastMock.success).toHaveBeenCalledWith("Node settings saved.", { id: "node-settings-save" }));
	});

	it("saves a feature switch from the General Features card and says a restart is needed", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, schedulerEnabled: true, workSessionsEnabled: true }),
		});
		renderPage("general");
		await waitFor(() =>
			expect((screen.getByTestId("node-settings-feature-work-sessions") as HTMLInputElement).checked).toBe(true),
		);

		fireEvent.click(screen.getByTestId("node-settings-feature-scheduler"));
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { schedulerEnabled: false, maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
		await waitFor(() =>
			expect(toastMock.success).toHaveBeenCalledWith(
				"Node settings saved. Some changes wait for a node restart; the banner at the top lists them.",
				{ id: "node-settings-save" },
			),
		);
	});

	it("invalidates the capability probes when a feature switch was saved", async () => {
		const queryClient = renderPage("general");
		const invalidate = vi.spyOn(queryClient, "invalidateQueries");
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());

		fireEvent.click(screen.getByTestId("node-settings-feature-graph-workflows"));
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		const capabilityKeys = [
			["getDevelopmentCapability"],
			["getGraphWorkflowCapability"],
			["getWorkSessionCapability"],
			["getTranscriptionRuntimeStatus"],
		];
		await waitFor(() => {
			for (const queryKey of capabilityKeys) {
				expect(invalidate).toHaveBeenCalledWith({ queryKey });
			}
		});
	});

	it("leaves the capability probes alone when no feature switch was saved", async () => {
		const queryClient = renderPage("chat");
		const invalidate = vi.spyOn(queryClient, "invalidateQueries");
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());

		clickSwitch("node-settings-enable-tools");
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() => expect(invalidate).toHaveBeenCalledWith({ queryKey: ["getNodeSettings"] }));
		await waitFor(() => expect(invalidate).toHaveBeenCalledTimes(3));
		expect(invalidate).not.toHaveBeenCalledWith({ queryKey: ["getDevelopmentCapability"] });
	});

	it("invalidates every Default Assistant tool offer and the tool catalog when web access was saved", async () => {
		const queryClient = renderPage("knowledge");
		const invalidate = vi.spyOn(queryClient, "invalidateQueries");
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());

		clickSwitch("node-settings-web-access-enabled");
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() => {
			expect(invalidate).toHaveBeenCalledWith({ queryKey: fakeQueryKey("getDefaultAssistantToolOffer") });
			expect(invalidate).toHaveBeenCalledWith({ queryKey: fakeQueryKey("getToolCatalog") });
		});
	});

	it("keeps the plain saved notice when only live fields changed", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, defaultModelName: "loaded-model" }),
		});
		renderPage("chat");
		await screen.findByDisplayValue("loaded-model");

		// enableTools is re-read per send/regenerate — no restart involved.
		clickSwitch("node-settings-enable-tools");
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { enableTools: false, maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
		await waitFor(() => expect(toastMock.success).toHaveBeenCalledWith("Node settings saved.", { id: "node-settings-save" }));
	});

	it("saves the web-access switch and a cleared SearXNG URL", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, webAccessEnabled: false, webSearchSearxngUrl: "http://localhost:8888" }),
		});
		renderPage("knowledge");
		await screen.findByDisplayValue("http://localhost:8888");

		const toggle = screen.getByTestId("node-settings-web-access-enabled");
		fireEvent.click(toggle.querySelector("input[type='checkbox']") ?? toggle);
		fireEvent.change(screen.getByTestId("node-settings-web-search-searxng-url"), { target: { value: "" } });
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { webAccessEnabled: true, webSearchSearxngUrl: null, maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
	});

	it("refuses to save a relative SearXNG URL, returns to its section and flags the field", async () => {
		renderPage("knowledge");
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());

		fireEvent.change(screen.getByTestId("node-settings-web-search-searxng-url"), { target: { value: "/search" } });
		// Saving from another section still lands the operator on the invalid field.
		openSection("chat");
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		// This file mocks i18n, so the field's invalid state is asserted here; the bundle copy is asserted in
		// NodeSettingsWebAccessCard.test.tsx.
		await waitFor(() =>
			expect(screen.getByTestId("node-settings-web-search-searxng-url").getAttribute("aria-invalid")).toBe("true"),
		);
		expect(generatedMock.saveFn).not.toHaveBeenCalled();
	});

	// One-click recommended-reranker download: response-state handling.
	it("downloads the recommended reranker on a fresh start — shows progress and duplicate-guards the button", async () => {
		renderPage("knowledge");
		const button = await screen.findByTestId("node-settings-reranker-download-recommended");

		fireEvent.click(button);

		// The generated mutation fires (no body/params), the fresh start marks the model in-flight, and the shared
		// download-progress panel appears keyed on that model while the button is duplicate-guarded (disabled).
		await waitFor(() => expect(generatedMock.downloadRerankerFn).toHaveBeenCalledTimes(1));
		await waitFor(() => expect(screen.getByTestId("model-fit-download-card")).toBeTruthy());
		expect(screen.getByTestId("model-fit-download-row-bge-reranker-v2-m3")).toBeTruthy();
		expect((screen.getByTestId("node-settings-reranker-download-recommended") as HTMLButtonElement).disabled).toBe(true);
		expect(toastMock.info).toHaveBeenCalled();
	});

	it("shows an already-installed notice and no progress panel when the reranker is already installed", async () => {
		generatedMock.downloadRerankerFn.mockResolvedValueOnce({
			modelName: "bge-reranker-v2-m3",
			repoId: "BAAI/bge-reranker-v2-m3",
			quant: "Q4_K_M",
			alreadyInstalled: true,
			alreadyInFlight: false,
		});

		renderPage("knowledge");
		const button = await screen.findByTestId("node-settings-reranker-download-recommended");

		fireEvent.click(button);

		await waitFor(() => expect(generatedMock.downloadRerankerFn).toHaveBeenCalledTimes(1));
		// Already-installed surfaces an info notice, never marks in-flight, and shows no download-progress panel.
		await waitFor(() => expect(toastMock.info).toHaveBeenCalled());
		expect(screen.queryByTestId("model-fit-download-card")).toBeNull();
		expect((screen.getByTestId("node-settings-reranker-download-recommended") as HTMLButtonElement).disabled).toBe(false);
	});

	// One-click recommended-embedding download: response-state handling. Mirrors the reranker download above — the
	// embedding model is not a node-settings field, so this only exercises the button + shared progress feed.
	it("downloads the recommended embedding model on a fresh start — shows progress and duplicate-guards the button", async () => {
		renderPage("knowledge");
		const button = await screen.findByTestId("node-settings-embedding-download-recommended");

		fireEvent.click(button);

		await waitFor(() => expect(generatedMock.downloadEmbeddingFn).toHaveBeenCalledTimes(1));
		await waitFor(() => expect(screen.getByTestId("model-fit-download-card")).toBeTruthy());
		expect(screen.getByTestId("model-fit-download-row-nomic-embed-text-v1.5")).toBeTruthy();
		expect((screen.getByTestId("node-settings-embedding-download-recommended") as HTMLButtonElement).disabled).toBe(true);
		expect(toastMock.info).toHaveBeenCalled();
	});

	it("shows an already-installed notice and no progress panel when the embedding model is already installed", async () => {
		generatedMock.downloadEmbeddingFn.mockResolvedValueOnce({
			modelName: "nomic-embed-text-v1.5",
			repoId: "nomic-ai/nomic-embed-text-v1.5-GGUF",
			quant: "Q4_K_M",
			alreadyInstalled: true,
			alreadyInFlight: false,
		});

		renderPage("knowledge");
		const button = await screen.findByTestId("node-settings-embedding-download-recommended");

		fireEvent.click(button);

		await waitFor(() => expect(generatedMock.downloadEmbeddingFn).toHaveBeenCalledTimes(1));
		await waitFor(() => expect(toastMock.info).toHaveBeenCalled());
		expect(screen.queryByTestId("model-fit-download-card")).toBeNull();
		expect((screen.getByTestId("node-settings-embedding-download-recommended") as HTMLButtonElement).disabled).toBe(false);
	});

	// Clearing the pending preset lives in page state, not in the model: the model-level guard covers
	// buildNodeSettingsRequest, this covers the handler that decides what to hand it.
	it("clears the pending preset when a switch is edited after a preset click", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({
				...settingsResponse,
				externalAccessProfile: "offline",
				autoCheckApplicationUpdates: false,
				autoCheckRuntimeUpdates: false,
				autoProvisionFirstRunModel: false,
			}),
		});
		renderPage("privacy");
		await screen.findByDisplayValue("Offline / Manual");

		// Pick Recommended, then turn provisioning back off by hand. Sending the profile too would let the server honor
		// the preset and discard the operator's switch.
		fireEvent.click(screen.getByTestId("node-settings-external-access-profile"));
		// Scoped to this select's own listbox: "Recommended" also appears in the llama.cpp runtime card.
		const profileListbox = screen.getByRole("listbox", { name: "Profile", hidden: true });
		fireEvent.click(within(profileListbox).getByRole("option", { name: "Recommended", hidden: true }));
		const provisioning = screen.getByTestId("node-settings-auto-provision-first-run-model");
		fireEvent.click(provisioning.querySelector("input[type='checkbox']") ?? provisioning);
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: {
					autoCheckApplicationUpdates: true,
					autoCheckRuntimeUpdates: true,
					maxMessageRequestTimeoutSeconds: 600,
				},
			}),
		);
	});

	it("refuses a default knowledge result count above the maximum and flags it in its section", async () => {
		renderPage("knowledge");
		await waitFor(() => expect(generatedMock.getNodeSettingsOptions).toHaveBeenCalled());

		fireEvent.change(await screen.findByTestId("node-settings-knowledge-max-results"), { target: { value: "3" } });
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(screen.getByTestId("node-settings-knowledge-default-results").getAttribute("aria-invalid")).toBe("true"),
		);
		expect(generatedMock.saveFn).not.toHaveBeenCalled();
	});

	it("saves a return to automatic prompt-cache memory as a null clear", async () => {
		generatedMock.getNodeSettingsOptions.mockReturnValue({
			queryKey: ["getNodeSettings"],
			queryFn: async () => ({ ...settingsResponse, llamaChatCacheRamMiB: 2048 }),
		});
		renderPage("runtime");

		await screen.findByDisplayValue("2048 MiB");
		fireEvent.click(screen.getByRole("radio", { name: "Automatic" }));

		expect(saveBarStatus()).toBe("1 unsaved changes · 1 need a restart");
		fireEvent.click(screen.getByTestId("node-settings-save-button"));

		await waitFor(() =>
			expect(generatedMock.saveFn.mock.calls[0]?.[0]).toEqual({
				body: { llamaChatCacheRamMiB: null, maxMessageRequestTimeoutSeconds: 600 },
			}),
		);
	});

	describe("settings search", () => {
		const isShown = (element: Element): boolean => element.closest('[style*="display: none"]') === null;
		const search = (query: string): void => {
			fireEvent.change(screen.getByTestId("node-settings-search"), { target: { value: query } });
		};
		const searchStatus = (): string => screen.getByTestId("node-settings-search-status").textContent ?? "";

		it("filters the cards of every section by the text they render and says when nothing matches", async () => {
			renderPage("general");
			await screen.findByTestId("node-settings-section-content-general");

			search("worker limits");

			// The Usage card matched from another section; a card without the words is hidden, not unmounted.
			const workerCard = await screen.findByTestId("node-settings-worker-card");
			await waitFor(() => expect(searchStatus()).toBe("1 matching cards"));
			expect(isShown(workerCard)).toBe(true);
			expect(isShown(screen.getByTestId("node-settings-local-chat-card"))).toBe(false);
			expect(screen.queryByTestId("node-settings-section-content-general")).toBeNull();

			search("no such setting");

			await waitFor(() => expect(searchStatus()).toBe("No settings match “no such setting”."));
			expect(isShown(workerCard)).toBe(false);
		});

		it("matches a section's name and keeps all of its cards", async () => {
			renderPage("general");
			await screen.findByTestId("node-settings-section-content-general");

			search("Usage & limits");

			const workerCard = await screen.findByTestId("node-settings-worker-card");
			await waitFor(() => expect(isShown(screen.getByTestId("node-settings-usage-rates-card"))).toBe(true));
			expect(isShown(workerCard)).toBe(true);
			expect(isShown(screen.getByTestId("node-settings-local-chat-card"))).toBe(false);
		});

		it("leaves the advanced sections out in Simple mode until the operator asks to search them", async () => {
			generatedMock.getNodeSettingsOptions.mockReturnValue({
				queryKey: ["getNodeSettings"],
				queryFn: async () => ({ ...settingsResponse, uiMode: "simple" }),
			});
			renderPage("general");
			await screen.findByTestId("node-settings-advanced-sections-toggle");

			search("worker limits");

			await waitFor(() => expect(searchStatus()).toBe("No settings match “worker limits”."));
			expect(screen.queryByTestId("node-settings-worker-card")).toBeNull();

			fireEvent.click(screen.getByTestId("node-settings-search-show-advanced"));

			expect(isShown(await screen.findByTestId("node-settings-worker-card"))).toBe(true);
			await waitFor(() => expect(searchStatus()).toBe("1 matching cards"));
		});

		it("keeps a card's unsaved input, and the same field, when a search starts and ends", async () => {
			renderPage("general");
			const typed = (await screen.findByTestId("node-change-password-current")) as HTMLInputElement;
			fireEvent.change(typed, { target: { value: "typed-but-unsaved" } });

			search("worker limits");
			await waitFor(() => expect(searchStatus()).toBe("1 matching cards"));
			expect(isShown(typed)).toBe(false);
			search("");

			await screen.findByTestId("node-settings-section-content-general");
			const after = screen.getByTestId("node-change-password-current") as HTMLInputElement;
			expect(after).toBe(typed);
			expect(after.value).toBe("typed-but-unsaved");
			await waitFor(() => expect(isShown(after)).toBe(true));
			expect(isShown(screen.getByTestId("node-settings-worker-card"))).toBe(false);
		});

		it("clears on Escape, focuses the first match on Enter and gives way to a picked section", async () => {
			renderPage("general");
			await screen.findByTestId("node-settings-section-content-general");
			const input = screen.getByTestId("node-settings-search");

			search("worker limits");
			await waitFor(() => expect(searchStatus()).toBe("1 matching cards"));
			fireEvent.keyDown(input, { key: "Enter" });
			expect(document.activeElement).toBe(screen.getByTestId("node-settings-max-response-size"));

			fireEvent.keyDown(input, { key: "Escape" });
			expect((input as HTMLInputElement).value).toBe("");
			expect(await screen.findByTestId("node-settings-section-content-general")).toBeTruthy();

			search("worker limits");
			await screen.findByTestId("node-settings-search-results");
			openSection("knowledge");

			expect(await screen.findByTestId("node-settings-section-content-knowledge")).toBeTruthy();
			expect((screen.getByTestId("node-settings-search") as HTMLInputElement).value).toBe("");
		});

		it("keeps the focus in the search box on an Enter or Escape that belongs to an IME composition", async () => {
			renderPage("general");
			await screen.findByTestId("node-settings-section-content-general");
			const input = screen.getByTestId("node-settings-search");
			input.focus();

			search("worker limits");
			await waitFor(() => expect(searchStatus()).toBe("1 matching cards"));
			fireEvent.keyDown(input, { key: "Enter", isComposing: true });
			fireEvent.keyDown(input, { key: "Enter", keyCode: 229 });
			fireEvent.keyDown(input, { key: "Escape", keyCode: 229 });
			expect(document.activeElement).toBe(input);
			expect((input as HTMLInputElement).value).toBe("worker limits");

			fireEvent.keyDown(input, { key: "Enter" });
			expect(document.activeElement).toBe(screen.getByTestId("node-settings-max-response-size"));
		});
	});
});
