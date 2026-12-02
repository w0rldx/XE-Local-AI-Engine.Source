// @vitest-environment jsdom

// The page is composition, so what is pinned here is the WIRING nothing else can hold: which mode one search param
// picks, that a definition load reaches the editor's dirty check, that Save is gated on both dirtiness and the
// server's answer, and that a Pause node's decision buttons come from the DEFINITION rather than from the panel's
// fallback. Every component below is real; only the three things jsdom cannot host are stood in for.

import { cleanup, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { HttpResponse, http } from "msw";
import { afterEach, describe, expect, it, vi } from "vitest";

// React Flow measures its container and jsdom reports 0×0, so a real `<ReactFlow>` paints no viewport and no card —
// the same note the canvas and run-graph tests carry. The editor hook's own change application and `layout` stay real.
vi.mock("@xyflow/react", async (importOriginal) => {
	const actual = await importOriginal<typeof import("@xyflow/react")>();
	return {
		...actual,
		Background: () => null,
		Controls: () => null,
		Handle: () => null,
		ReactFlowProvider: ({ children }: { readonly children: React.ReactNode }) => children,
		useReactFlow: () => ({ screenToFlowPosition: () => ({ x: 0, y: 0 }), fitView: () => Promise.resolve(true) }),
		// One button per node, so a card click is reachable: selecting a node is a search-param write, and that write is
		// what the navigation guard used to block. A click reports React Flow's select change and then the click itself, as
		// React Flow does; the editor selects from the first, the run view from the second. The edges are echoed as text.
		ReactFlow: ({
			nodes,
			edges,
			onNodeClick,
			onNodesChange,
		}: {
			readonly nodes?: readonly { readonly id: string }[];
			readonly edges?: readonly { readonly source: string; readonly target: string }[];
			readonly onNodeClick?: (event: unknown, node: { readonly id: string }) => void;
			readonly onNodesChange?: (changes: import("@xyflow/react").NodeChangeset) => void;
		}) => (
			<div data-testid="react-flow">
				{(nodes ?? []).map((node) => (
					<button
						key={node.id}
						type="button"
						data-testid={`flow-node-${node.id}`}
						onClick={(event) => {
							onNodesChange?.(new actual.NodeChangeset([{ type: "select", id: node.id, selected: true }]));
							onNodeClick?.(event, node);
						}}
					>
						{node.id}
					</button>
				))}
				<output data-testid="flow-edges">{(edges ?? []).map((edge) => `${edge.source}>${edge.target}`).join(",")}</output>
			</div>
		),
	};
});

// Monaco is ~3 MB behind a lazy import and wants a layout engine. The documents are other files' subject.
vi.mock("@/core/ui/components/CodeEditor/CodeEditor", () => ({
	CodeEditor: ({ value, "data-testid": testId }: { value: string; "data-testid"?: string }) => (
		<textarea data-testid={testId} readOnly={true} value={value} />
	),
}));

// `useUnsavedChangesGuard` reaches for router context; the confirm-driving half is its own file's subject. Here the
// blocker is inert (so the page renders without the async memory-router mount) but RECORDED, because the predicate the
// page hands it is the whole of "does selecting a node count as leaving the editor".
interface BlockerOpts {
	readonly shouldBlockFn: (args: { current: { pathname: string }; next: { pathname: string } }) => boolean;
}

const blockerMock = vi.hoisted(() =>
	vi.fn((_options: BlockerOpts) => ({ status: "idle", proceed: undefined, reset: undefined })),
);

vi.mock("@tanstack/react-router", async (importOriginal) => ({
	...(await importOriginal<typeof import("@tanstack/react-router")>()),
	useBlocker: blockerMock,
}));

/** The predicate the page most recently gave the router, asked about a move that keeps the pathname. */
function blocksSameRouteMove(): boolean {
	const options = blockerMock.mock.calls.at(-1)?.[0];
	if (options === undefined) {
		throw new Error("the page never armed the navigation guard");
	}
	return options.shouldBlockFn({ current: { pathname: "/graph-workflows" }, next: { pathname: "/graph-workflows" } });
}

// The hub is exercised in `useGraphWorkflowRunHub.test.tsx`; here it only has to not reach for a real socket.
vi.mock("@/core/api/signalr/SharedHubConnection", () => ({
	acquireHubConnection: () => ({
		connection: { state: "Disconnected", on: vi.fn(), off: vi.fn(), invoke: vi.fn(async () => undefined) },
		whenStarted: Promise.resolve(),
		onReconnected: () => vi.fn(),
		onReconnecting: () => vi.fn(),
		onClosed: () => vi.fn(),
		release: vi.fn(),
	}),
}));

// The download itself is the browser's; what the page owes is the bytes and the name it hands over.
const saveBlobMock = vi.hoisted(() => vi.fn((_blob: Blob, _fileName: string) => undefined));
vi.mock("@/core/api/utils/DownloadBlob", () => ({ saveBlob: saveBlobMock }));

import { ConfirmProvider } from "@/core/ui/components/ConfirmProvider/ConfirmProvider";
import { toast } from "@/core/ui/notifications/Toast";
import type { GraphWorkflowGraph, GraphWorkflowSelection } from "@/features/graphWorkflows/models/GraphWorkflowModels";
import { GraphWorkflowsPage } from "@/features/graphWorkflows/pages/GraphWorkflowsPage";
import { GRAPH_WORKFLOW_SAMPLES } from "@/features/graphWorkflows/samples/GraphWorkflowSamples";
import {
	eightNodeGraph,
	graphWorkflowDefinition,
	graphWorkflowDefinitionSummary,
	graphWorkflowEvents,
	graphWorkflowRun,
	graphWorkflowRunSummary,
	graphWorkflowTestIds,
	graphWorkflowTools,
	pendingPauseNodeRun,
} from "@/features/graphWorkflows/test/GraphWorkflowFixtures";
import en from "@/locales/en.json";
import { jsonRoute, localApiPath } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { renderWithProviders } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

setupMswServer();

const definitionId = graphWorkflowTestIds.definition;
const runId = graphWorkflowTestIds.run;

function editorRoutes(graph: GraphWorkflowGraph = eightNodeGraph) {
	return [
		jsonRoute("get", "graph-workflows/definitions", { definitions: [graphWorkflowDefinitionSummary()] }),
		jsonRoute("get", `graph-workflows/definitions/${definitionId}`, graphWorkflowDefinition({ graph })),
	];
}

/**
 * The run and the definition it was started from. `graph` is BOTH the run's pinned graph and the definition's current
 * one, which is the ordinary case; `definitionNow` overrides only the definition, standing in for an edit made after
 * the run started. The run response always carries a graph, so there is no "no pinned graph" variant here — the canvas
 * model's own tests cover that notice.
 */
function runViewRoutes(
	graph: GraphWorkflowGraph = eightNodeGraph,
	options: { readonly definitionNow?: GraphWorkflowGraph } = {},
) {
	return [
		jsonRoute("get", `graph-workflows/runs/${runId}`, graphWorkflowRun({ graph })),
		jsonRoute("get", "graph-workflows/runs", { runs: [graphWorkflowRunSummary()] }),
		// The run view's event trail sits in a kept-mounted tab, so it is read whichever tab a case looks at.
		jsonRoute("get", `graph-workflows/runs/${runId}/events`, graphWorkflowEvents()),
		jsonRoute(
			"get",
			`graph-workflows/definitions/${definitionId}`,
			graphWorkflowDefinition(
				options.definitionNow === undefined
					? { graph }
					: { graph: options.definitionNow, graphHash: "sha256:someone-saved-since" },
			),
		),
	];
}

/**
 * The server's structural check. `valid: false` is what puts an error on a node, so both answers are needed, and
 * `warnings` is the second, non-blocking list: `valid` stays `errors.length === 0` whatever is in it.
 */
function validateRoute(body: {
	valid: boolean;
	errors?: { key: string | null; message: string }[];
	warnings?: { key: string | null; message: string }[];
}) {
	return http.post(localApiPath("graph-workflows/definitions/validate"), () =>
		HttpResponse.json({ valid: body.valid, errors: body.errors ?? [], warnings: body.warnings ?? [], nodeCount: 8 }),
	);
}

function renderPage(selection: GraphWorkflowSelection) {
	const onSelectionChange = vi.fn();
	renderWithProviders(
		<ConfirmProvider>
			<GraphWorkflowsPage selection={selection} onSelectionChange={onSelectionChange} />
		</ConfirmProvider>,
	);
	return { onSelectionChange };
}

/** Auto-arrange is the one edit that dirties the canvas without making the graph invalid, so Save stays reachable. */
async function openAndDirty(): Promise<void> {
	await waitFor(() => {
		expect(screen.getByTestId("gw-page-definition-name").textContent).toBe("Analyze → review → read");
	});
	fireEvent.click(screen.getByTestId("graph-workflow-auto-arrange"));
	await waitFor(() => {
		expect(screen.getByTestId<HTMLButtonElement>("gw-page-save").disabled).toBe(false);
	});
}

describe("GraphWorkflowsPage", () => {
	afterEach(() => {
		cleanup();
	});

	it("shows the editor and its definition list when the selection carries no run", async () => {
		server.use(...editorRoutes());

		renderPage({});

		expect(await screen.findByTestId("gw-definition-list")).toBeDefined();
		expect(screen.queryByTestId("graph-workflow-run-toolbar")).toBeNull();
	});

	it("shows the run view — toolbar and node-run table — as soon as a runId is in the selection", async () => {
		server.use(...runViewRoutes());

		renderPage({ definitionId, runId, tab: "runs" });

		expect(await screen.findByTestId("graph-workflow-run-toolbar")).toBeDefined();
		expect(await screen.findByTestId("graph-workflow-node-run-table")).toBeDefined();
		// The editor is not merely hidden behind a tab: one search param picks the whole mode.
		expect(screen.queryByTestId("gw-definition-list")).toBeNull();
	});

	it("opens a definition through the selection rather than through page state", async () => {
		server.use(...editorRoutes());
		const { onSelectionChange } = renderPage({});

		fireEvent.click(await screen.findByTestId(`gw-definition-open-${definitionId}`));

		// Exactly this, with no run and no node carried over: picking a workflow opens ITS editor.
		expect(onSelectionChange).toHaveBeenCalledWith({ definitionId });
	});

	describe("New workflow", () => {
		/** Captures the create body and answers a new definition, so the page can open what it created. */
		function createRoute(): { readonly posted: () => { name: string; graph: GraphWorkflowGraph } | undefined } {
			let body: { name: string; graph: GraphWorkflowGraph } | undefined;
			server.use(
				http.post(localApiPath("graph-workflows/definitions"), async ({ request }) => {
					body = (await request.json()) as { name: string; graph: GraphWorkflowGraph };
					return HttpResponse.json(graphWorkflowDefinition({ name: body.name, graph: body.graph }));
				}),
			);
			return { posted: () => body };
		}

		it("posts the picked sample's graph and opens the definition it created", async () => {
			server.use(...editorRoutes());
			const { posted } = createRoute();
			const { onSelectionChange } = renderPage({});
			const sample = en.pages.graphWorkflows.samples.parallelPerspectives;

			fireEvent.click(await screen.findByTestId("gw-definition-create"));
			fireEvent.click(await screen.findByTestId("gw-definition-meta-sample"));
			fireEvent.click(await screen.findByRole("option", { name: sample.name, hidden: true }));
			fireEvent.click(screen.getByTestId("gw-definition-meta-submit"));

			await waitFor(() => {
				expect(onSelectionChange).toHaveBeenCalledWith({ definitionId });
			});
			expect(posted()?.name).toBe(sample.name);
			expect(posted()?.graph).toEqual(GRAPH_WORKFLOW_SAMPLES.find((entry) => entry.id === "parallel-perspectives")?.graph);
		});

		it("binds a Development sample's repository nodes to the read-only repository agent before posting it", async () => {
			const agent = (id: string, allowedToolNames: string[]) => ({
				id,
				name: id,
				instructions: "Do the thing.",
				kind: "Single",
				allowedToolNames,
				isDefaultAssistant: false,
				toolApprovals: {},
				playbookEnabled: false,
				defaultTemporaryChat: false,
				memoryExtractionEnabled: false,
				disableBaseScaffold: false,
				disableToolRelevanceFilter: false,
				allowedSkillIds: [],
				version: 1,
				createdAtUtc: 1_700_000_000_000,
				updatedAtUtc: 1_700_000_000_000,
			});
			const writer = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
			const reader = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
			server.use(
				...editorRoutes(),
				jsonRoute("get", "agents", {
					items: [agent(writer, ["read_file", "write_file"]), agent(reader, ["list_files", "read_file", "search_text"])],
				}),
			);
			const { posted } = createRoute();
			renderPage({});

			fireEvent.click(await screen.findByTestId("gw-definition-create"));
			fireEvent.click(await screen.findByTestId("gw-definition-meta-sample"));
			fireEvent.click(await screen.findByRole("option", { name: en.pages.graphWorkflows.samples.devIntake.name, hidden: true }));
			fireEvent.click(screen.getByTestId("gw-definition-meta-submit"));

			await waitFor(() => {
				expect(posted()).toBeDefined();
			});
			const bound = (posted()?.graph.nodes ?? [])
				.filter((node) => (node.config as Record<string, unknown> | undefined)?.["repository"] === true)
				.map((node) => [node.key, (node.config as Record<string, unknown>)["agentDefinitionId"]]);
			// A writing agent is never picked, however early it is listed: the sample's agents only read.
			expect(bound).toEqual([
				["answer", reader],
				["plan", reader],
			]);
		});

		it("posts the Start-to-End starter graph when no sample was picked", async () => {
			server.use(...editorRoutes());
			const { posted } = createRoute();
			renderPage({});

			fireEvent.click(await screen.findByTestId("gw-definition-create"));
			fireEvent.change(await screen.findByTestId("gw-definition-meta-name"), { target: { value: "Scratch" } });
			fireEvent.click(screen.getByTestId("gw-definition-meta-submit"));

			await waitFor(() => {
				expect(posted()?.graph.nodes?.map((node) => node.kind)).toEqual(["Start", "End"]);
			});
		});
	});

	it("loads the definition into the editor clean, and only enables Save once the canvas differs", async () => {
		server.use(...editorRoutes());

		renderPage({ definitionId });

		const save = await screen.findByTestId<HTMLButtonElement>("gw-page-save");
		// A definition that was saved by this editor reads clean on reopen — nothing to save yet.
		expect(save.disabled).toBe(true);

		await openAndDirty();
	});

	it("keeps Save disabled while the graph has a structural problem, however dirty the canvas is", async () => {
		// No End node, and no stored positions. The missing positions are what make it dirty on open, so
		// Save being disabled here can only be the structural rule — not "nothing has changed".
		const noEndGraph: GraphWorkflowGraph = {
			schemaVersion: 1,
			nodes: [
				{ key: "start", kind: "Start", label: "Start", config: { inputSchema: null, defaultInput: null } },
				{ key: "work", kind: "Agent", label: "Work", config: {} },
			],
			edges: [{ key: "e1", from: "start", to: "work" }],
		};
		server.use(...editorRoutes(noEndGraph));

		renderPage({ definitionId });

		// The laid-out canvas is unsaved work, presented as a normal state rather than as a failure.
		expect(await screen.findByTestId("gw-page-unsaved-layout")).toBeDefined();
		expect(screen.getByTestId<HTMLButtonElement>("gw-page-save").disabled).toBe(true);
		expect(screen.getByTestId("graph-workflow-validation-unkeyed").textContent).toMatch(/no End node/i);
	});

	it("offers Rename on a graph whose only unsaved change is the layout computed on open, until the content changes", async () => {
		const noLayoutGraph: GraphWorkflowGraph = {
			...eightNodeGraph,
			nodes: eightNodeGraph.nodes?.map(({ position: _position, ...node }) => node),
		};
		server.use(...editorRoutes(noLayoutGraph));

		renderPage({ definitionId });

		expect(await screen.findByTestId("gw-page-unsaved-layout")).toBeDefined();
		expect(screen.getByTestId<HTMLButtonElement>("gw-page-rename").disabled).toBe(false);

		fireEvent.click(screen.getByTestId("graph-workflow-palette-agent"));
		await waitFor(() => {
			expect(screen.getByTestId<HTMLButtonElement>("gw-page-rename").disabled).toBe(true);
		});
	});

	it("keeps Rename off after a position-only change on a graph with a stored layout", async () => {
		server.use(...editorRoutes());

		renderPage({ definitionId });

		await waitFor(() => {
			expect(screen.getByTestId<HTMLButtonElement>("gw-page-rename").disabled).toBe(false);
		});
		// Auto-arrange moves nodes and nothing else: the same change a drag makes.
		await openAndDirty();
		expect(screen.getByTestId<HTMLButtonElement>("gw-page-rename").disabled).toBe(true);
	});

	it("connects the selected node from its panel through the editor's own rules, refusing a second plain edge", async () => {
		server.use(
			...editorRoutes(),
			// The open node's inspector fills the agent, model and tool pickers.
			jsonRoute("get", "agents", { items: [] }),
			jsonRoute("get", "models", { items: [] }),
			jsonRoute("get", "graph-workflows/tools", graphWorkflowTools()),
		);
		renderPage({ definitionId, nodeKey: "lookup" });

		const target = await screen.findByTestId("gw-node-connect-target");
		const connect = async (key: string): Promise<void> => {
			fireEvent.click(target);
			fireEvent.click(await screen.findByRole("option", { name: new RegExp(`\\(${key}\\)$`), hidden: true }));
			fireEvent.click(screen.getByTestId("gw-node-connect-submit"));
		};
		const edgesFrom = (): string[] =>
			(screen.getByTestId("flow-edges").textContent ?? "").split(",").filter((edge) => edge.startsWith("lookup>"));

		// `e6` already joins lookup to fanout without a condition: the editor refuses the duplicate, as it does a drag.
		await connect("fanout");
		expect(screen.getByTestId("graph-workflow-editor-notice").textContent).toContain("without a condition");
		expect(edgesFrom()).toEqual(["lookup>fanout"]);

		await connect("merge");
		expect(edgesFrom()).toEqual(["lookup>fanout", "lookup>merge"]);
	});

	// Clicking a card with unsaved edits opened "Discard unsaved changes?", because selecting a node
	// writes `nodeKey` through the router and the guard blocked every transition. Configuring the node you just added
	// must not cost you the graph.
	it("lets a dirty editor select a node without treating it as leaving the editor", async () => {
		server.use(...editorRoutes());
		const { onSelectionChange } = renderPage({ definitionId });
		await openAndDirty();

		fireEvent.click(screen.getByTestId("flow-node-analyze"));

		expect(onSelectionChange).toHaveBeenCalledWith({ definitionId, nodeKey: "analyze" });
		// Still dirty, and still guarded against a real departure — only the same-route move is let through.
		expect(screen.getByTestId<HTMLButtonElement>("gw-page-save").disabled).toBe(false);
		expect(blocksSameRouteMove()).toBe(false);
	});

	it("refuses to start a run from a dirty canvas and says why", async () => {
		server.use(...editorRoutes());

		renderPage({ definitionId });
		await openAndDirty();

		expect(screen.getByTestId<HTMLButtonElement>("gw-page-start-run").disabled).toBe(true);
		expect(screen.getByTestId("gw-page-save-first").textContent).toMatch(/Save first/i);
	});

	it("renders the saved-elsewhere alert when the save loses the version race", async () => {
		server.use(
			...editorRoutes(),
			validateRoute({ valid: true }),
			http.put(localApiPath(`graph-workflows/definitions/${definitionId}`), () =>
				HttpResponse.json(
					{
						type: "about:blank",
						title: "Conflict",
						status: 409,
						detail: "The definition version does not match.",
						conflictType: "GraphWorkflowDefinitionConflict",
					},
					{ status: 409, headers: { "content-type": "application/problem+json" } },
				),
			),
		);

		renderPage({ definitionId });
		await openAndDirty();
		fireEvent.click(screen.getByTestId("gw-page-save"));

		expect(await screen.findByTestId("gw-page-save-conflict")).toBeDefined();
		expect(screen.getByTestId("gw-page-reload")).toBeDefined();
	});

	it("attaches a server validation error to the node it names and never writes the definition", async () => {
		const put = vi.fn();
		server.use(
			...editorRoutes(),
			validateRoute({ valid: false, errors: [{ key: "review", message: "This Pause offers a decision no edge routes." }] }),
			http.put(localApiPath(`graph-workflows/definitions/${definitionId}`), () => {
				put();
				return HttpResponse.json(graphWorkflowDefinition({ version: 2 }));
			}),
		);

		renderPage({ definitionId });
		await openAndDirty();
		fireEvent.click(screen.getByTestId("gw-page-save"));

		const issue = await screen.findByTestId("graph-workflow-validation-issue-review");
		expect(issue.textContent).toBe("This Pause offers a decision no edge routes.");
		// A refused graph costs no version bump: the write is not attempted at all.
		expect(put).not.toHaveBeenCalled();
	});

	it("offers a Pause node exactly the decisions the run's graph allows, with that graph's prompt", async () => {
		// Approve ONLY — the decision panel's own fallback is ["Approve", "Reject"], so a Reject button here would mean
		// the page never passed the Pause config down.
		const approveOnly: GraphWorkflowGraph = {
			...eightNodeGraph,
			nodes: (eightNodeGraph.nodes ?? []).map((node) =>
				node.key === "review"
					? { ...node, config: { prompt: "Approve the analysis?", allowedDecisions: ["Approve"], requireComment: false } }
					: node,
			),
		};
		server.use(
			...runViewRoutes(approveOnly),
			jsonRoute("get", `graph-workflows/runs/${runId}/nodes/review`, pendingPauseNodeRun()),
		);

		renderPage({ definitionId, runId, nodeKey: "review", tab: "runs" });

		expect(await screen.findByTestId("graph-workflow-decision-Approve")).toBeDefined();
		expect(screen.queryByTestId("graph-workflow-decision-Reject")).toBeNull();
		expect(screen.getByTestId("graph-workflow-decision-prompt").textContent).toBe("Approve the analysis?");
	});
	it("reads the run's PINNED graph, not the edited definition, and only says the definition moved on", async () => {
		// The Pause was renamed and re-prompted in the definition since. jsdom measures React Flow at 0x0 so no card
		// paints here (the view's own suite mocks it); the decision panel is the observable that names WHICH graph the
		// page read, and it must be the one the run pinned.
		const definitionNow: GraphWorkflowGraph = {
			...eightNodeGraph,
			nodes: (eightNodeGraph.nodes ?? []).map((node) =>
				node.key === "review"
					? { ...node, config: { prompt: "Sign this off?", allowedDecisions: ["Approve"], requireComment: false } }
					: node,
			),
		};
		server.use(
			...runViewRoutes(eightNodeGraph, { definitionNow }),
			jsonRoute("get", `graph-workflows/runs/${runId}/nodes/review`, pendingPauseNodeRun()),
		);

		renderPage({ definitionId, runId, nodeKey: "review", tab: "runs" });

		expect((await screen.findByTestId("graph-workflow-decision-prompt")).textContent).toBe("Approve the analysis?");
		// The pinned graph allows both; the edited definition allows only Approve, so a Reject button proves the source.
		expect(screen.getByTestId("graph-workflow-decision-Reject")).toBeDefined();
		// Informational, not a degradation: the banner never says the connections are unknown.
		const banner = screen.getByTestId("graph-workflow-run-graph-mismatch");
		expect(banner.textContent).toContain("the graph the run itself ran on");
		expect(banner.textContent).not.toContain("nodes only");
	});

	it("says nothing about the graph when the definition still is the one the run ran on", async () => {
		server.use(...runViewRoutes());

		renderPage({ definitionId, runId, tab: "runs" });

		expect(await screen.findByTestId("graph-workflow-node-run-table")).toBeDefined();
		expect(screen.queryByTestId("graph-workflow-run-graph-mismatch")).toBeNull();
	});

	it("shows a server warning without blocking the save, and keeps it through the save's own reload", async () => {
		const put = vi.fn();
		// The write bumps the version, and the GET answers the NEW one from then on — which is what makes the
		// definition query refetch and the editor reload. Answering version 1 forever hid the bug this pins: the
		// reload mints a fresh graph object, and pinning the server's answer by reference erased the warning.
		let version = 1;
		let stored: GraphWorkflowGraph = eightNodeGraph;
		server.use(
			jsonRoute("get", "graph-workflows/definitions", { definitions: [graphWorkflowDefinitionSummary()] }),
			http.get(localApiPath(`graph-workflows/definitions/${definitionId}`), () =>
				HttpResponse.json(graphWorkflowDefinition({ version, graph: stored })),
			),
			validateRoute({
				valid: true,
				warnings: [{ key: "done", message: "'done' is reached only through the Pause node 'review'." }],
			}),
			// Stores what it was sent, the way the real endpoint does: the reload has to answer the graph that was
			// SAVED, or the editor reloads a different document and the warning is right to disappear.
			http.put(localApiPath(`graph-workflows/definitions/${definitionId}`), async ({ request }) => {
				put();
				stored = ((await request.json()) as { graph: GraphWorkflowGraph }).graph;
				version = 2;
				return HttpResponse.json(graphWorkflowDefinition({ version: 2, graph: stored }));
			}),
		);

		renderPage({ definitionId });
		await openAndDirty();
		fireEvent.click(screen.getByTestId("gw-page-save"));

		const warnings = await screen.findByTestId("graph-workflow-validation-warnings");
		expect(warnings.textContent).toContain("reached only through the Pause node");
		// Non-blocking on both counts: the write went through, and nothing joined the red half.
		await waitFor(() => {
			expect(put).toHaveBeenCalled();
		});
		// The reload lands here: version 2, a fresh graph object for the same document, and Save clean again.
		await waitFor(() => {
			expect(screen.getByTestId<HTMLButtonElement>("gw-page-save").disabled).toBe(true);
		});
		expect(screen.getByTestId("graph-workflow-validation-warnings").textContent).toContain("reached only through the Pause node");
		expect(screen.queryByTestId("graph-workflow-validation-unkeyed")).toBeNull();
		expect(screen.queryByTestId("graph-workflow-validation-issues")).toBeNull();
	});

	it("clears a warning the same way it clears an error — on the next edit", async () => {
		server.use(
			...editorRoutes(),
			validateRoute({
				valid: true,
				warnings: [{ key: "done", message: "'done' is reached only through the Pause node 'review'." }],
			}),
		);

		renderPage({ definitionId });
		// Validated on the graph as STORED, so the auto-arrange below is a real edit rather than a repeat of one.
		await waitFor(() => {
			expect(screen.getByTestId("gw-page-definition-name").textContent).toBe("Analyze → review → read");
		});
		fireEvent.click(screen.getByTestId("gw-page-validate"));
		expect(await screen.findByTestId("graph-workflow-validation-warnings")).toBeDefined();

		// The server's answer is about the graph it was asked about; moving every node makes it a different graph.
		fireEvent.click(screen.getByTestId("graph-workflow-auto-arrange"));

		await waitFor(() => {
			expect(screen.queryByTestId("graph-workflow-validation-warnings")).toBeNull();
		});
	});
	it("selects nothing when a server issue names a key the canvas no longer holds", async () => {
		// A stale key used to fall through to `selectEdge`, which — with a node open — cleared that node's selection
		// and closed the panel the operator was working in, to select an edge that does not exist.
		server.use(
			...editorRoutes(),
			validateRoute({ valid: false, errors: [{ key: "deleted-node", message: "This node is gone." }] }),
			// It opens a node, and the inspector fills the agent, model and tool pickers.
			jsonRoute("get", "agents", { items: [] }),
			jsonRoute("get", "models", { items: [] }),
			jsonRoute("get", "graph-workflows/tools", graphWorkflowTools()),
		);

		const { onSelectionChange } = renderPage({ definitionId, nodeKey: "analyze" });
		await openAndDirty();
		fireEvent.click(screen.getByTestId("gw-page-save"));
		const chip = await screen.findByTestId("graph-workflow-validation-issue-deleted-node");
		onSelectionChange.mockClear();

		fireEvent.click(chip);

		expect(onSelectionChange).not.toHaveBeenCalled();
	});

	describe("Import and export", () => {
		const sharedGraph: GraphWorkflowGraph = {
			schemaVersion: 1,
			nodes: [
				{ key: "start", kind: "Start", position: { x: 0, y: 0 }, config: { inputSchema: null, defaultInput: null } },
				{
					key: "fetch",
					kind: "Tool",
					position: { x: 0, y: 160 },
					config: { toolName: "web_fetch", arguments: {}, allowedUrls: ["https://www.example.com/listings/"] },
				},
				{ key: "end", kind: "End", position: { x: 0, y: 320 }, config: { outcome: "done", resultPath: null } },
			],
			edges: [
				{ key: "e1", from: "start", to: "fetch" },
				{ key: "e2", from: "fetch", to: "end" },
			],
		};
		const shareFile = {
			format: "xe-graph-workflow",
			formatVersion: 1,
			name: "Listings report",
			description: "Fetches one listing page.",
			graph: sharedGraph,
		};

		function pickFile(text: string): void {
			fireEvent.change(screen.getByTestId("gw-definition-import-file"), {
				target: { files: [new File([text], "shared.graph-workflow.json", { type: "application/json" })] },
			});
		}

		function importRoute(status = 201): { readonly posted: () => Record<string, unknown> | undefined } {
			let body: Record<string, unknown> | undefined;
			server.use(
				http.post(localApiPath("graph-workflows/definitions/import"), async ({ request }) => {
					body = (await request.json()) as Record<string, unknown>;
					return status === 201
						? HttpResponse.json(graphWorkflowDefinition({ name: String(body["name"]), graph: sharedGraph }), { status })
						: HttpResponse.json({ title: "Web access is off.", status }, { status });
				}),
			);
			return { posted: () => body };
		}

		it("prefills the dialog from the file, names the allowlist, and posts the file with the edited name", async () => {
			server.use(...editorRoutes());
			const { posted } = importRoute();
			const { onSelectionChange } = renderPage({});

			await screen.findByTestId("gw-definition-import");
			pickFile(JSON.stringify(shareFile));

			const name = await screen.findByTestId<HTMLInputElement>("gw-definition-meta-name");
			expect(name.value).toBe("Listings report");
			expect(screen.getByTestId<HTMLTextAreaElement>("gw-definition-meta-description").value).toBe("Fetches one listing page.");
			expect(screen.getByTestId("gw-definition-meta-fetches-under").textContent).toBe(
				"This workflow fetches pages under: https://www.example.com/listings/",
			);
			// No sample picker: an import already has its graph.
			expect(screen.queryByTestId("gw-definition-meta-sample")).toBeNull();

			fireEvent.change(name, { target: { value: "My listings" } });
			fireEvent.click(screen.getByTestId("gw-definition-meta-submit"));

			await waitFor(() => {
				expect(onSelectionChange).toHaveBeenCalledWith({ definitionId });
			});
			expect(posted()).toEqual({ ...shareFile, name: "My listings" });
		});

		it("keeps the dialog open and opens nothing when the server refuses the import", async () => {
			server.use(...editorRoutes());
			importRoute(400);
			const { onSelectionChange } = renderPage({});

			await screen.findByTestId("gw-definition-import");
			pickFile(JSON.stringify(shareFile));
			fireEvent.click(await screen.findByTestId("gw-definition-meta-submit"));

			await waitFor(() => {
				expect(screen.getByTestId<HTMLButtonElement>("gw-definition-meta-submit").dataset["loading"]).toBeUndefined();
			});
			expect(screen.getByTestId("gw-definition-meta-dialog")).toBeDefined();
			expect(onSelectionChange).not.toHaveBeenCalled();
		});

		it("refuses a file that is not a workflow export without opening the dialog", async () => {
			server.use(...editorRoutes());
			const { posted } = importRoute();
			const toastError = vi.spyOn(toast, "error");
			renderPage({});

			await screen.findByTestId("gw-definition-import");
			pickFile(JSON.stringify({ format: "something-else" }));

			await waitFor(() => {
				expect(toastError).toHaveBeenCalledWith("This file is not a workflow export.");
			});
			toastError.mockRestore();
			expect(screen.queryByTestId("gw-definition-meta-dialog")).toBeNull();
			expect(posted()).toBeUndefined();
		});

		it("refuses a workflow whose compact import request is over the 1 MiB cap", async () => {
			server.use(...editorRoutes());
			const toastError = vi.spyOn(toast, "error");
			renderPage({});

			await screen.findByTestId("gw-definition-import");
			pickFile(JSON.stringify({ ...shareFile, description: "x".repeat(1024 * 1024) }));

			await waitFor(() => {
				expect(toastError).toHaveBeenCalledWith("This workflow is over 1 MiB, the most an import accepts.");
			});
			expect(screen.queryByTestId("gw-definition-meta-dialog")).toBeNull();
			toastError.mockRestore();
		});

		it("downloads the saved definition's export under its slug, and refuses while the canvas is dirty", async () => {
			saveBlobMock.mockClear();
			server.use(
				...editorRoutes(),
				jsonRoute("get", `graph-workflows/definitions/${definitionId}/export`, { ...shareFile, name: "Analyze → review → read" }),
			);
			renderPage({ definitionId });

			const exportButton = await screen.findByTestId<HTMLButtonElement>("gw-page-export");
			await waitFor(() => {
				expect(exportButton.disabled).toBe(false);
			});
			fireEvent.click(exportButton);

			await waitFor(() => {
				expect(saveBlobMock).toHaveBeenCalledTimes(1);
			});
			const [blob, fileName] = saveBlobMock.mock.calls[0] as [Blob, string];
			expect(fileName).toBe("analyze-review-read.graph-workflow.json");
			expect(JSON.parse(await blob.text())).toEqual({ ...shareFile, name: "Analyze → review → read" });

			await openAndDirty();
			expect(screen.getByTestId<HTMLButtonElement>("gw-page-export").disabled).toBe(true);
		});
	});

	it("opens the stored definition's settings under that title, with the Allow actions switch", async () => {
		server.use(...editorRoutes());
		renderPage({ definitionId });

		const settings = await screen.findByTestId<HTMLButtonElement>("gw-page-rename");
		await waitFor(() => {
			expect(settings.disabled).toBe(false);
		});
		fireEvent.click(settings);

		const dialog = await screen.findByTestId("gw-definition-meta-dialog");
		expect(within(dialog).getByText(en.pages.graphWorkflows.page.renameTitle)).toBeDefined();
		expect(en.pages.graphWorkflows.page.renameTitle).toBe("Workflow settings");
		expect(within(dialog).getByTestId<HTMLInputElement>("gw-definition-meta-allow-actions").checked).toBe(false);
	});

	it("offers a Result tab only once the run carries its End node's result, and renders it there", async () => {
		// Listed first: the first matching handler answers.
		server.use(jsonRoute("get", `graph-workflows/runs/${runId}`, graphWorkflowRun({ output: "# Bericht" })), ...runViewRoutes());

		renderPage({ definitionId, runId, tab: "result" });

		expect((await screen.findByTestId("graph-workflow-run-result-markdown")).querySelector("h1")?.textContent).toBe("Bericht");
		expect(screen.getByTestId("gw-page-tab-result")).toBeDefined();
	});

	it("falls back to the graph when a result link opens a run with no output yet", async () => {
		server.use(...runViewRoutes());

		renderPage({ definitionId, runId, tab: "result" });

		expect(await screen.findByTestId("graph-workflow-node-run-table")).toBeDefined();
		expect(screen.queryByTestId("gw-page-tab-result")).toBeNull();
	});
});
