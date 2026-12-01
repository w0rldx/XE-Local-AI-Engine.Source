import { Badge } from "@mantine/core";
import { useTranslation } from "react-i18next";

const fitBadges: Readonly<Record<string, { readonly color: string; readonly key: string }>> = {
	Fits: { color: "green", key: "fits" },
	Tight: { color: "yellow", key: "tight" },
	WontFit: { color: "red", key: "wontFit" },
};

/** The node's fit estimate for a variant; an unknown verdict shows nothing rather than a guess. */
export function RuntimeFitBadge({ verdict }: { readonly verdict: string | null | undefined }) {
	const { t } = useTranslation();
	const badge = verdict ? fitBadges[verdict] : undefined;
	return badge ? (
		<Badge size="sm" variant="light" color={badge.color}>
			{t(`pages.models.gguf.download.fit.${badge.key}`)}
		</Badge>
	) : null;
}
