// @vitest-environment jsdom

import { cleanup, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { KnowledgeSearchPanel } from "@/features/knowledge/components/KnowledgeSearchPanel";
import type { KnowledgeSearchHit } from "@/features/knowledge/models/KnowledgeModels";
import type { UseKnowledgeSearchResult } from "@/features/knowledge/queries/useKnowledgeSearch";
import { renderWithMantine } from "@/test/MantineTestRender";

const securityDocumentNames: ReadonlyMap<string, string> = new Map([["doc-1", "12-security-and-privacy.md"]]);

function hit(overrides: Partial<KnowledgeSearchHit> = {}): KnowledgeSearchHit {
	return {
		documentId: "doc-1",
		chunkId: "chunk-1",
		title: "A title",
		content: "some content",
		source: "knowledge-base",
		score: 0.5,
		scoreKind: "Fusion",
		chunkIndex: 0,
		documentStatus: "Indexed",
		servingLastKnownGood: false,
		collectionId: "DEFAULT",
		contentKind: "prose",
		startOffset: 0,
		endOffset: 12,
		...overrides,
	};
}

function searchBag(
	results: readonly KnowledgeSearchHit[],
	degradations: UseKnowledgeSearchResult["degradations"] = [],
	weakMatch: boolean | null = null,
): UseKnowledgeSearchResult {
	return {
		results,
		degradations,
		weakMatch,
		isSearching: false,
		error: undefined,
		hasSearched: true,
		lastQuery: "q",
		search: vi.fn(),
		reset: vi.fn(),
	};
}

function stubMatchMedia(): void {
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
}

describe("KnowledgeSearchPanel disclosure badge", () => {
	beforeEach(() => {
		stubMatchMedia();
	});

	afterEach(() => {
		cleanup();
	});

	it("shows the last-known-good badge only on stale hits", () => {
		renderWithMantine(
			<KnowledgeSearchPanel
				search={searchBag([
					hit({ chunkId: "fresh", documentStatus: "Indexed", servingLastKnownGood: false }),
					hit({ chunkId: "stale", documentStatus: "Pending", servingLastKnownGood: true }),
				])}
			/>,
		);

		// Exactly one of the two rendered hits (the pending re-index) discloses last-known-good.
		expect(screen.getAllByTestId("knowledge-last-known-good")).toHaveLength(1);
	});

	it("shows no badge when every hit is freshly indexed", () => {
		renderWithMantine(<KnowledgeSearchPanel search={searchBag([hit({ servingLastKnownGood: false })])} />);

		expect(screen.queryByTestId("knowledge-last-known-good")).toBeNull();
	});
});

describe("KnowledgeSearchPanel score kind", () => {
	beforeEach(() => {
		stubMatchMedia();
	});

	afterEach(() => {
		cleanup();
	});

	// Formatting and localization live in KnowledgeScoreBadge.test.tsx; this only proves each hit renders its kind.
	it("renders a score-kind badge per hit instead of a bare number", () => {
		renderWithMantine(
			<KnowledgeSearchPanel
				search={searchBag([
					hit({ chunkId: "reranked", score: 7.3312, scoreKind: "Rerank" }),
					hit({ chunkId: "fused", score: 0.03125, scoreKind: "Fusion" }),
				])}
			/>,
		);

		expect(screen.getAllByTestId("knowledge-score-kind").map((badge) => badge.textContent)).toEqual([
			"Reranked Cross-encoder relevance 7.33",
			"Hybrid match Fusion score 0.031",
		]);
	});
});

describe("KnowledgeSearchPanel hit title", () => {
	beforeEach(() => {
		stubMatchMedia();
	});

	afterEach(() => {
		cleanup();
	});

	it("labels a hit with the document's display name instead of the GUID storage path", () => {
		renderWithMantine(
			<KnowledgeSearchPanel
				documentNames={securityDocumentNames}
				search={searchBag([hit({ documentId: "doc-1", title: "48ecbdcd-2b4c-4fa4-b748-d368a2510168.md" })])}
			/>,
		);

		expect(screen.getByTestId("knowledge-search-hit-title").textContent).toBe("12-security-and-privacy.md");
	});

	it("falls back to the server title when the document's name is not known", () => {
		renderWithMantine(
			<KnowledgeSearchPanel
				documentNames={new Map([["other-doc", "12-security-and-privacy.md"]])}
				search={searchBag([hit({ documentId: "doc-1", title: "48ecbdcd-2b4c-4fa4-b748-d368a2510168.md" })])}
			/>,
		);

		expect(screen.getByTestId("knowledge-search-hit-title").textContent).toBe("48ecbdcd-2b4c-4fa4-b748-d368a2510168.md");
	});

	it("keeps the heading path as the section sub-label beneath the resolved name", () => {
		renderWithMantine(
			<KnowledgeSearchPanel
				documentNames={securityDocumentNames}
				search={searchBag([hit({ documentId: "doc-1", section: "Encryption at rest" })])}
			/>,
		);

		expect(screen.getByTestId("knowledge-search-hit-title").textContent).toBe("12-security-and-privacy.md");
		expect(screen.queryByText("Encryption at rest")).not.toBeNull();
	});

	it("labels every hit from the same document identically", () => {
		renderWithMantine(
			<KnowledgeSearchPanel
				documentNames={securityDocumentNames}
				search={searchBag([
					hit({ chunkId: "chunk-1", documentId: "doc-1", section: "Encryption at rest" }),
					hit({ chunkId: "chunk-2", documentId: "doc-1", section: "Key rotation" }),
				])}
			/>,
		);

		const titles = screen.getAllByTestId("knowledge-search-hit-title");
		expect(titles).toHaveLength(2);
		expect(titles.map((title) => title.textContent)).toEqual(["12-security-and-privacy.md", "12-security-and-privacy.md"]);
	});
});

describe("KnowledgeSearchPanel degradation notice", () => {
	beforeEach(() => {
		stubMatchMedia();
	});

	afterEach(() => {
		cleanup();
	});

	it("names a cold reranker instead of serving fusion order silently", () => {
		renderWithMantine(<KnowledgeSearchPanel search={searchBag([hit()], ["RerankerUnavailable"])} />);

		expect(screen.getByTestId("knowledge-search-degradation-RerankerUnavailable").textContent).toContain(
			"The reranker is not ready yet",
		);
		expect(screen.queryByTestId("knowledge-search-degradation-LexicalOnly")).toBeNull();
	});

	it("names an embedder change instead of serving stale vectors silently", () => {
		renderWithMantine(<KnowledgeSearchPanel search={searchBag([hit()], ["EmbedderChanged"])} />);

		expect(screen.getByTestId("knowledge-search-degradation-EmbedderChanged").textContent).toContain(
			"The embedding model changed since some documents were indexed",
		);
	});

	it("asks for a re-select of a stale embedder pin, not a reindex", () => {
		renderWithMantine(<KnowledgeSearchPanel search={searchBag([hit()], ["LexicalOnly", "EmbedderStale"])} />);

		const notice = screen.getByTestId("knowledge-search-degradation-EmbedderStale").textContent ?? "";
		expect(notice).toContain("Re-select it in Node Settings");
		expect(notice).not.toContain("reindexed");
		expect(screen.queryByTestId("knowledge-search-degradation-EmbedderChanged")).toBeNull();
	});

	it("skips a degradation value it has no notice for instead of throwing", () => {
		const unknown = "SomethingNewer" as UseKnowledgeSearchResult["degradations"][number];
		renderWithMantine(<KnowledgeSearchPanel search={searchBag([hit()], [unknown, "LexicalOnly"])} />);

		expect(screen.queryByTestId("knowledge-search-degradation-SomethingNewer")).toBeNull();
		expect(screen.getByTestId("knowledge-search-degradation-LexicalOnly")).toBeTruthy();
	});

	it("shows no notice when the full pipeline ran", () => {
		renderWithMantine(<KnowledgeSearchPanel search={searchBag([hit()])} />);

		expect(screen.queryByTestId(/knowledge-search-degradation-/)).toBeNull();
	});
});

describe("KnowledgeSearchPanel weak-match notice", () => {
	beforeEach(() => {
		stubMatchMedia();
	});

	afterEach(() => {
		cleanup();
	});

	it("says the documents hold no strong match when the reranked best hit scored low, and keeps the hits", () => {
		renderWithMantine(<KnowledgeSearchPanel search={searchBag([hit({ scoreKind: "Rerank", score: -2.1 })], [], true)} />);

		expect(screen.getByTestId("knowledge-search-weak-match").textContent).toContain("No strong match in your documents");
		expect(screen.getByTestId("knowledge-search-results")).toBeTruthy();
	});

	it.each([false, null])("shows no weak-match notice when the verdict is %s", (weakMatch) => {
		renderWithMantine(<KnowledgeSearchPanel search={searchBag([hit()], [], weakMatch)} />);

		expect(screen.queryByTestId("knowledge-search-weak-match")).toBeNull();
	});
});
