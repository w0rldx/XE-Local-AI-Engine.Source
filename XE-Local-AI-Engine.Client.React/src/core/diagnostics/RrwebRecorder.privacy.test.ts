// @vitest-environment jsdom

import { expect, it } from "vitest";

import { useDeveloperModeStore } from "@/core/dev-tools/stores/DeveloperModeStore";
import { getRrwebSegment, startRrwebRecording, stopRrwebRecording, unpackRrwebEvent } from "@/core/diagnostics/RrwebRecorder";

it("keeps layout and clicks without recording descriptive attributes or URLs", async () => {
	const url = window.location.href;
	const button = document.createElement("button");
	const link = document.createElement("a");
	button.className = "replay-trigger";
	button.title = "private-title";
	button.setAttribute("aria-label", "private-label");
	button.setAttribute("aria-braillelabel", "private-braille");
	button.style.width = "123px";
	button.textContent = "private-body";
	document.body.append(button);
	try {
		window.history.replaceState(null, "", "?q=private-query");
		useDeveloperModeStore.setState({ developerMode: true });
		await startRrwebRecording();

		button.title = "private-update";
		button.style.height = "56px";
		button.setAttribute("aria-expanded", "true");
		link.className = "replay-link";
		link.href = "/private-link";
		link.dataset["src"] = "/private-preview";
		link.style.backgroundImage = "url(/private-background)";
		link.setAttribute("aria-description", "private-description");
		button.after(link);
		await Promise.resolve(); // Deliver the mutation records before clicking.
		button.click();

		const events = getRrwebSegment().map(unpackRrwebEvent);
		expect(events).toContainEqual(expect.objectContaining({ type: 4, data: expect.objectContaining({ href: "about:blank" }) }));
		const initial = JSON.stringify(events.find((event) => event.type === 2));
		expect(initial).toContain("replay-trigger");
		expect(initial).toContain("123px");
		const changes = JSON.stringify(events.filter((event) => event.type === 3));
		expect(changes).toContain("replay-link");
		expect(changes).toContain("56px");
		expect(changes).toContain("aria-expanded");
		expect(events).toContainEqual(expect.objectContaining({ type: 3, data: expect.objectContaining({ source: 2, type: 2 }) }));
		expect(JSON.stringify(events)).not.toContain("private-");
		expect(button.title).toBe("private-update");
	} finally {
		stopRrwebRecording();
		useDeveloperModeStore.setState({ developerMode: false });
		window.history.replaceState(null, "", url);
		button.remove();
		link.remove();
	}
});
