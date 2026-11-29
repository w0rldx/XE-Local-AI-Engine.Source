// @vitest-environment jsdom

import { QueryClient, QueryClientProvider, useQuery } from "@tanstack/react-query";
import { act, cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import { nodeChatQueryKeys } from "@/core/chat/queries/NodeChatQueryKeys";
import { useVisibleAssistantReplyCount } from "@/features/onboarding/hooks/useVisibleAssistantReplyCount";

function ReplyCount({ queryClient }: { queryClient: QueryClient }) {
	return <span data-testid="reply-count">{useVisibleAssistantReplyCount(queryClient, true)}</span>;
}

const replyKey = [...nodeChatQueryKeys.conversations(), "detail", "c1"];

// Builds a query the cache has not seen, which makes the cache notify its subscribers during this render.
function FreshQuery() {
	useQuery({ queryKey: ["fresh-query"], queryFn: () => new Promise<never>(() => undefined) });
	return null;
}

describe("useVisibleAssistantReplyCount", () => {
	afterEach(() => {
		cleanup();
		vi.restoreAllMocks();
	});

	// Seen live: a tool card's catalog query, first built during the card's render, updated the first-run choices card
	// mid-render ("Cannot update a component while rendering a different component").
	it("does not update while another component builds a query during its render", () => {
		const consoleError = vi.spyOn(console, "error").mockImplementation(() => undefined);
		const queryClient = new QueryClient();

		const view = render(
			<QueryClientProvider client={queryClient}>
				<ReplyCount queryClient={queryClient} />
			</QueryClientProvider>,
		);
		// As in a tool turn: a reply lands in the cache and, in the same render, a tool card builds its catalog query.
		act(() => {
			queryClient.setQueryData(replyKey, { messages: [{ role: "assistant", content: "Hello" }] });
			view.rerender(
				<QueryClientProvider client={queryClient}>
					<ReplyCount queryClient={queryClient} />
					<FreshQuery />
				</QueryClientProvider>,
			);
		});

		expect(screen.getByTestId("reply-count").textContent).toBe("1");
		const renderPhaseUpdates = consoleError.mock.calls.filter((call) => String(call[0]).includes("Cannot update a component"));
		expect(renderPhaseUpdates).toEqual([]);
	});

	it("still counts a reply that lands in the cache afterwards", async () => {
		const queryClient = new QueryClient();
		render(<ReplyCount queryClient={queryClient} />);

		act(() => {
			queryClient.setQueryData(replyKey, { messages: [{ role: "assistant", content: "Hello" }] });
		});

		await waitFor(() => expect(screen.getByTestId("reply-count").textContent).toBe("1"));
	});
});
