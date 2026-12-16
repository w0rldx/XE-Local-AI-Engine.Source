import { createFileRoute, redirect } from "@tanstack/react-router";
import { z } from "zod";

import { nodeCapabilities, nodeRoutePaths } from "@/capabilities/NodeCapabilities";
import { SwarmStudioPage } from "@/features/swarms/pages/SwarmStudioPage";

export const Route = createFileRoute("/_layout/swarms")({
	beforeLoad: () => {
		if (!nodeCapabilities.agentManagement) {
			throw redirect({ to: nodeRoutePaths.home });
		}
	},
	validateSearch: z.object({ workspaceId: z.uuid().toLowerCase().optional().catch(undefined) }),
	component: SwarmStudioRoute,
});

function SwarmStudioRoute() {
	const { workspaceId } = Route.useSearch();
	const navigate = Route.useNavigate();
	return (
		<SwarmStudioPage
			key={workspaceId}
			workspaceId={workspaceId}
			onSelect={(id) => navigate({ search: { workspaceId: id } }).catch(() => undefined)}
		/>
	);
}
