// @vitest-environment jsdom

// The editor's rules, tested on the hook rather than through the canvas: jsdom gives React Flow a 0×0 viewport, so a
// connect gesture can never be made with a pointer here. What `onConnect` DOES with a connection is the behavior that
// matters, and it is fully reachable by calling it.

import { act, renderHook } from "@testing-library/react";
import { NodeChangeset } from "@xyflow/react";
import { describe, expect, it } from "vitest";

import { useGraphWorkflowEditor } from "@/features/graphWorkflows/hooks/useGraphWorkflowEditor";
import { GRAPH_WORKFLOW_MAX_NODES, type GraphWorkflowGraph } from "@/features/graphWorkflows/models/GraphWorkflowModels";
import { eightNodeGraph } from "@/features/graphWorkflows/test/GraphWorkflowFixtures";

/** The fixture graph minus the named edges, so a test can author the gap the rule under test is about. */
function withoutEdges(...keys: readonly string[]): GraphWorkflowGraph {
	return { ...eightNodeGraph, edges: (eightNodeGraph.edges ?? []).filter((edge) => !keys.includes(edge.key ?? "")) };
}

function connection(source: string, target: string, sourceHandle?: string) {
	return { source, target, sourceHandle: sourceHandle ?? null, targetHandle: null };
}

/** `Start → a → Pause → b → End`, with the Pause's out-edge missing so a test can wire it. */
const pauseChain: GraphWorkflowGraph = {
	schemaVersion: 1,
	nodes: [
		{ key: "start", kind: "Start", position: { x: 0, y: 0 }, config: {} },
		{ key: "a", kind: "Agent", position: { x: 0, y: 80 }, config: { instructions: "Answer the question." } },
		{ key: "a2", kind: "Agent", position: { x: 160, y: 80 }, config: { instructions: "Answer it again." } },
		{ key: "hold", kind: "Pause", position: { x: 0, y: 160 }, config: { prompt: "Ship it?", allowedDecisions: ["Approve"] } },
		{ key: "b", kind: "Agent", position: { x: 0, y: 240 }, config: { instructions: "Use the answer." } },
		{ key: "done", kind: "End", position: { x: 0, y: 320 }, config: { outcome: "completed" } },
	],
	edges: [
		{ key: "e1", from: "start", to: "a" },
		{ key: "e1b", from: "start", to: "a2" },
		{ key: "e2", from: "a", to: "hold" },
		{ key: "e3", from: "b", to: "done" },
	],
};

describe("useGraphWorkflowEditor Pause context edges", () => {
	it("carries the answer around a Pause the author wires, and says so", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(pauseChain));

		act(() => {
			result.current.onConnect(connection("hold", "b", "Approve"));
		});

		// Without this edge `b` would read `{decision, comment, payload}` and never `a`'s answer.
		const context = result.current.edges.find((edge) => edge.source === "a" && edge.target === "b");
		expect(context?.label).toBe("context");
		expect(context?.data?.condition).toBeUndefined();
		expect(result.current.lastNotice?.rule).toBe("pauseContextEdgeAdded");
	});

	it("leaves a deleted context edge deleted until the Pause is wired again", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(pauseChain));

		act(() => {
			result.current.onConnect(connection("hold", "b", "Approve"));
		});
		const added = result.current.edges.find((edge) => edge.source === "a" && edge.target === "b");
		expect(added).toBeDefined();

		act(() => {
			result.current.removeEdge(added?.id ?? "");
		});
		// A connect somewhere else must not argue with the operator about an edge they just removed — and neither may
		// one that wires the pause's OUT side to a different node, which cannot have starved `b`.
		act(() => {
			result.current.onConnect(connection("start", "done"));
		});
		act(() => {
			result.current.onConnect(connection("hold", "done", "Approve"));
		});

		expect(result.current.edges.some((edge) => edge.source === "a" && edge.target === "b")).toBe(false);

		// Wiring something INTO the pause can starve any successor, so that gesture offers the edge once more. `a`'s own
		// edge goes first, because a Pause fed by TWO branches is one this pass leaves alone.
		act(() => {
			result.current.removeEdge("e2");
		});
		act(() => {
			result.current.onConnect(connection("a2", "hold"));
		});

		expect(result.current.edges.some((edge) => edge.source === "a2" && edge.target === "b")).toBe(true);
	});

	it("leaves a Pause that two branches feed alone, because only one of them will run", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(pauseChain));

		act(() => {
			result.current.onConnect(connection("hold", "b", "Approve"));
		});
		const context = result.current.edges.find((edge) => edge.source === "a" && edge.target === "b");
		act(() => {
			result.current.removeEdge(context?.id ?? "");
		});

		// `a2 → hold` gives the Pause a second nearest ancestor. Feeding `b` from both would make `b` wait on a branch
		// that never ran, and an `All` node with a dead inbound edge is SKIPPED — the affordance would delete `b`.
		const announced = result.current.lastNotice?.seq;
		act(() => {
			result.current.onConnect(connection("a2", "hold"));
		});

		expect(result.current.edges.some((edge) => edge.target === "b" && edge.data?.label === "context")).toBe(false);
		// Nothing was added, so nothing was announced: the notice still carries the sequence the first gesture gave it.
		expect(result.current.lastNotice?.seq).toBe(announced);
	});

	// The reverse order: the second Pause is already wired to `b`, so wiring the FIRST one is the only gesture that
	// will ever consider `b`. Without the walk through `second`, `b` reads an approval and never `a`'s answer.
	it("carries the answer past two consecutive Pause nodes wired back to front", () => {
		const twoPauses: GraphWorkflowGraph = {
			...pauseChain,
			nodes: [
				...(pauseChain.nodes ?? []),
				{ key: "hold2", kind: "Pause", position: { x: 0, y: 200 }, config: { prompt: "Sure?", allowedDecisions: ["Approve"] } },
			],
			edges: [
				{ key: "e1", from: "start", to: "a" },
				{ key: "e1b", from: "start", to: "a2" },
				{ key: "e2", from: "hold", to: "hold2" },
				{ key: "e2b", from: "hold2", to: "b" },
				{ key: "e3", from: "b", to: "done" },
			],
		};
		const { result } = renderHook(() => useGraphWorkflowEditor(twoPauses));

		act(() => {
			result.current.onConnect(connection("a", "hold"));
		});

		expect(result.current.edges.some((edge) => edge.source === "a" && edge.target === "hold2")).toBe(true);
		expect(result.current.edges.some((edge) => edge.source === "a" && edge.target === "b")).toBe(true);
	});
});

describe("useGraphWorkflowEditor palette", () => {
	it("mints kind-slugged keys in sequence and returns the new one", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(undefined));

		let first: string | undefined;
		let second: string | undefined;
		act(() => {
			first = result.current.addNode("Agent");
		});
		act(() => {
			second = result.current.addNode("Agent");
		});

		expect(first).toBe("agent-1");
		expect(second).toBe("agent-2");
		expect(result.current.nodes.map((node) => node.id)).toEqual(["agent-1", "agent-2"]);
		expect(result.current.nodes[0]?.type).toBe("agent");
		expect(result.current.nodes[0]?.data.kind).toBe("Agent");
		// An Agent node starts on three attempts, a structural kind on one.
		expect(result.current.nodes[0]?.data.maxAttempts).toBe(3);
	});

	it("drops a palette node into the first free slot rather than on top of an existing card", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(undefined));

		for (const _unused of [0, 1, 2]) {
			act(() => {
				result.current.addNode("Agent");
			});
		}
		expect(result.current.nodes.map((node) => node.position.y)).toEqual([80, 140, 200]);

		// Staggering by the node COUNT would put the next card back on 200, on top of the one already there.
		act(() => {
			result.current.removeNode("agent-2");
		});
		act(() => {
			result.current.addNode("Agent");
		});

		expect(result.current.nodes.map((node) => node.position.y).toSorted((left, right) => left - right)).toEqual([80, 140, 200]);
	});

	it("refuses a node past the cap, returns no key and reports the refusal", () => {
		const full: GraphWorkflowGraph = {
			schemaVersion: 1,
			nodes: Array.from({ length: GRAPH_WORKFLOW_MAX_NODES }, (_unused, index) => ({
				key: `n${index}`,
				kind: "Agent",
				position: { x: 0, y: index },
				config: {},
			})),
			edges: [],
		};
		const { result } = renderHook(() => useGraphWorkflowEditor(full));

		expect(result.current.canAddNode).toBe(false);

		let key: string | undefined = "not-called";
		act(() => {
			key = result.current.addNode("Agent");
		});

		expect(key).toBeUndefined();
		expect(result.current.nodes).toHaveLength(GRAPH_WORKFLOW_MAX_NODES);
		expect(result.current.lastNotice?.rule).toBe("tooManyNodes");

		act(() => {
			result.current.dismissNotice();
		});
		expect(result.current.lastNotice).toBeUndefined();

		// The same refusal a second time has to be visible again, which is what the sequence number is for.
		act(() => {
			result.current.addNode("Agent");
		});
		expect(result.current.lastNotice?.rule).toBe("tooManyNodes");
	});
});

describe("useGraphWorkflowEditor onConnect", () => {
	it("prefills a Condition false branch with no path, so the edge inherits the node's", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(withoutEdges("e4")));

		act(() => {
			result.current.onConnect(connection("check", "lookup", "false"));
		});

		const edge = result.current.edges.find((candidate) => candidate.source === "check" && candidate.target === "lookup");
		expect(edge?.sourceHandle).toBe("false");
		expect(edge?.label).toBe("false");
		expect(edge?.data?.label).toBe("false");
		expect(edge?.data?.condition).toEqual({ op: "Eq", value: "false" });
		expect(edge?.data?.condition?.path).toBeUndefined();
	});

	it("prefills a Pause decision branch in full and clears pauseDecisionUnroutable", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(withoutEdges("e5")));

		expect(result.current.issues).toContainEqual({ rule: "pauseDecisionUnroutable", subject: "review" });

		act(() => {
			result.current.onConnect(connection("review", "fanout", "Approve"));
		});

		const edge = result.current.edges.find((candidate) => candidate.source === "review" && candidate.target === "fanout");
		expect(edge?.sourceHandle).toBe("Approve");
		expect(edge?.label).toBe("Approve");
		expect(edge?.data?.condition).toEqual({ path: "output.decision", op: "Eq", value: '"Approve"' });
		expect(result.current.issues).not.toContainEqual({ rule: "pauseDecisionUnroutable", subject: "review" });
	});

	it("refuses a second unconditional edge over one pair but accepts a second conditional one", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));

		// `e6` already joins lookup → fanout unconditionally.
		act(() => {
			result.current.onConnect(connection("lookup", "fanout"));
		});

		expect(result.current.edges.filter((edge) => edge.source === "lookup" && edge.target === "fanout")).toHaveLength(1);
		expect(result.current.lastNotice?.rule).toBe("parallelEdgesBothUnconditional");

		// `review` → `done` is conditional (`e9`), so a second conditional edge over that pair is the legal shape.
		act(() => {
			result.current.onConnect(connection("review", "done", "Approve"));
		});

		expect(result.current.edges.filter((edge) => edge.source === "review" && edge.target === "done")).toHaveLength(2);
	});

	it("mints edge keys over the one namespace it shares with the nodes", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(undefined));

		act(() => {
			result.current.addNode("Start");
		});
		act(() => {
			result.current.addNode("End");
		});
		act(() => {
			result.current.onConnect(connection("start-1", "end-1"));
		});

		expect(result.current.edges[0]?.id).toBe("e1");
		expect(result.current.edges[0]?.data?.condition).toBeUndefined();
	});
});

describe("useGraphWorkflowEditor mutations", () => {
	it("patches node data without letting the kind or the key move", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));

		act(() => {
			result.current.updateNodeData("analyze", { label: "Renamed", kind: "End", key: "elsewhere" });
		});

		const node = result.current.nodes.find((candidate) => candidate.id === "analyze");
		expect(node?.data.label).toBe("Renamed");
		expect(node?.data.kind).toBe("Agent");
		expect(node?.data.key).toBe("analyze");
	});

	it("prunes a Pause out-edge when its decision stops being offered", () => {
		// React Flow stops DRAWING an edge whose source handle is gone, but the edge stays in the graph and still routes at
		// run time — so an operator who unticks `Reject` would save a branch they can no longer see.
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));

		expect(result.current.edges.some((edge) => edge.id === "e9")).toBe(true);

		act(() => {
			result.current.updateNodeData("review", { allowedDecisions: ["Approve"] });
		});

		// `e9` is the Reject branch; `e5`, the Approve one, is untouched.
		expect(result.current.edges.some((edge) => edge.id === "e9")).toBe(false);
		expect(result.current.edges.some((edge) => edge.id === "e5")).toBe(true);
		expect(result.current.issues).not.toContainEqual({ rule: "pauseDecisionUnroutable", subject: "review" });
	});

	it("leaves every edge alone when a Pause patch does not shrink its decisions", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));
		const before = result.current.edges.length;

		act(() => {
			result.current.updateNodeData("review", { prompt: "Ship it?" });
		});
		expect(result.current.edges).toHaveLength(before);

		act(() => {
			result.current.updateNodeData("review", { allowedDecisions: ["Approve", "Reject"] });
		});
		expect(result.current.edges).toHaveLength(before);
	});

	it("cascades a rename into the edges and refuses a collision or a bad charset", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));

		expect(result.current.renameNode("analyze", "check")).toBe("collision");
		expect(result.current.renameNode("analyze", "not a key")).toBe("invalid");

		act(() => {
			expect(result.current.renameNode("analyze", "analyse")).toBe("ok");
		});

		expect(result.current.nodes.some((node) => node.id === "analyse")).toBe(true);
		expect(result.current.edges.find((edge) => edge.id === "e1")?.target).toBe("analyse");
		expect(result.current.edges.find((edge) => edge.id === "e2")?.source).toBe("analyse");
	});

	it("clears an edge condition when the panel patches it away, and keeps the label in step", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));

		act(() => {
			result.current.updateEdgeData("e3", { condition: undefined, label: "" });
		});

		const edge = result.current.edges.find((candidate) => candidate.id === "e3");
		expect(edge?.data?.condition).toBeUndefined();
		expect(edge?.label).toBeUndefined();
	});

	it("removes a node together with every edge that touched it", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));

		act(() => {
			result.current.removeNode("review");
		});

		expect(result.current.nodes.some((node) => node.id === "review")).toBe(false);
		expect(result.current.edges.some((edge) => edge.source === "review" || edge.target === "review")).toBe(false);
		expect(result.current.issues.some((issue) => issue.rule === "unknownEdgeEndpoint")).toBe(false);
	});

	it("removes a single edge", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));

		act(() => {
			result.current.removeEdge("e9");
		});

		expect(result.current.edges.some((edge) => edge.id === "e9")).toBe(false);
	});

	it("auto-arranges every node onto the layout's positions", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));

		act(() => {
			result.current.autoArrange();
		});

		// Start is rank 0, and the layout is top-aligned, so it lands at the origin whatever it was saved at.
		expect(result.current.nodes.find((node) => node.id === "start")?.position).toEqual({ x: 0, y: 0 });
		// Every node keeps its data — an auto-arrange is a move, not a reload.
		expect(result.current.nodes).toHaveLength(8);
		expect(result.current.nodes.find((node) => node.id === "analyze")?.data.label).toBe("Analyze");
	});
});

describe("useGraphWorkflowEditor dirty state", () => {
	it("opens a saved graph clean, goes dirty on an edit, and is clean again once saved", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(eightNodeGraph));

		expect(result.current.isDirty).toBe(false);

		act(() => {
			result.current.updateNodeData("analyze", { label: "Analyse" });
		});
		expect(result.current.isDirty).toBe(true);

		act(() => {
			result.current.markSaved(result.current.graph);
		});
		expect(result.current.isDirty).toBe(false);
		// The canvas is untouched by a save: the operator keeps their viewport and their selection.
		expect(result.current.nodes.find((node) => node.id === "analyze")?.data.label).toBe("Analyse");
	});

	it("keeps a loaded graph's unreadable operator token open until the graph is replaced", () => {
		// `graphToCanvas` DROPS an `op` it cannot read, so the evidence is gone by the time `canvasToGraph` runs and a save
		// would quietly rewrite this branch as unconditional. The issue has to outlive every edit that is not a reload.
		const lossy: GraphWorkflowGraph = {
			...eightNodeGraph,
			edges: (eightNodeGraph.edges ?? []).map((edge) =>
				edge.key === "e3" ? { ...edge, condition: { op: "between", value: 1 } } : edge,
			),
		};
		const { result } = renderHook(() => useGraphWorkflowEditor(undefined));

		act(() => {
			result.current.reset(lossy);
		});
		expect(result.current.issues).toContainEqual({ rule: "unknownConditionOperator", subject: "e3" });

		act(() => {
			result.current.onNodesChange(new NodeChangeset([{ id: "analyze", type: "position", position: { x: 40, y: 40 } }]));
		});
		expect(result.current.nodes.find((node) => node.id === "analyze")?.position).toEqual({ x: 40, y: 40 });
		expect(result.current.issues).toContainEqual({ rule: "unknownConditionOperator", subject: "e3" });

		act(() => {
			result.current.markSaved(result.current.graph);
		});
		expect(result.current.issues).not.toContainEqual({ rule: "unknownConditionOperator", subject: "e3" });
	});

	it("reset loads another graph and moves the baseline with it", () => {
		const { result } = renderHook(() => useGraphWorkflowEditor(undefined));

		act(() => {
			result.current.addNode("Agent");
		});
		expect(result.current.isDirty).toBe(true);

		act(() => {
			result.current.reset(eightNodeGraph);
		});

		expect(result.current.isDirty).toBe(false);
		expect(result.current.nodes).toHaveLength(8);
		expect(result.current.lastNotice).toBeUndefined();
	});
});
