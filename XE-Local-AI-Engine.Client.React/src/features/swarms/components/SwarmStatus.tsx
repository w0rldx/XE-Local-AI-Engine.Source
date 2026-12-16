import { useTranslation } from "react-i18next";

import { StatusBadge } from "@/core/ui/components/StatusBadge/StatusBadge";

const colors: Record<string, string> = {
	Approval: "yellow",
	Proposed: "yellow",
	Approved: "cyan",
	EffectBlocked: "orange",
	Indeterminate: "red",
	Paused: "yellow",
	Listening: "cyan",
	Waiting: "cyan",
	Pausing: "yellow",
	Ready: "cyan",
	Running: "blue",
	Queued: "blue",
	Completed: "green",
	Blocked: "orange",
	Interrupted: "orange",
	Expired: "red",
	Exhausted: "red",
};

export function SwarmStatus({ status = "Unknown" }: { status?: string }) {
	const { t } = useTranslation();
	return (
		<StatusBadge
			color={colors[status] ?? "gray"}
			label={t(`pages.swarms.status.${status}`, status)}
			inProgress={status === "Running"}
		/>
	);
}
