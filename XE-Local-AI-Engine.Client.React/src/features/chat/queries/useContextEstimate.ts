import { useQuery } from "@tanstack/react-query";

import { ApiError } from "@/core/api/errors/ApiError";
import type { ConflictProblemDetails } from "@/core/api/models/ProblemDetails";
import { type ContextEstimateRequest, nodeChatQueryKeys } from "@/core/chat/queries/NodeChatQueryKeys";
import { nodeChatAdapter } from "@/features/chat/api/NodeChatAdapter";

/** The node's refusal of a model id it can no longer route (backend `NodeConflictProblemType.ModelStaleReference`). */
const modelStaleReferenceConflictType = "ModelStaleReference";

/** The estimate's answer for a stale model id: the node's re-select text instead of a snapshot. */
interface StaleModelEstimate {
	staleReference: string;
}

/**
 * Pre-send estimate of the fixed context parts (system prompt, instructions, tools) for the selected model and agent.
 * Fetched only while `enabled` (the popover is open and no last-round snapshot exists yet). A blank model name is the
 * node's default model, resolved server-side like a send without a model. Resolves to null when the node does not know
 * the model (404), and to the node's re-select text when the model id is stale (an expected refusal, not a failed
 * load). No interval: the estimate changes only when an input of the request changes, and every input is part of the key.
 */
export function useContextEstimate(request: ContextEstimateRequest, { enabled }: { enabled: boolean }) {
	return useQuery({
		queryKey: nodeChatQueryKeys.contextEstimate(request),
		queryFn: async ({ signal }) => {
			try {
				return await nodeChatAdapter.getContextEstimate(request, { signal });
			} catch (error) {
				if (
					error instanceof ApiError &&
					error.statusCode === 409 &&
					(error.apiProblemDetails as Partial<ConflictProblemDetails> | undefined)?.conflictType ===
						modelStaleReferenceConflictType
				) {
					return { staleReference: error.message } satisfies StaleModelEstimate;
				}
				throw error;
			}
		},
		enabled,
		staleTime: 30_000,
	});
}
