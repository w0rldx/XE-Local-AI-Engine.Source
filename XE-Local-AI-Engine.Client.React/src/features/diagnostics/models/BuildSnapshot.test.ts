import "fake-indexeddb/auto";

import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { useDeveloperModeStore } from "@/core/dev-tools/stores/DeveloperModeStore";
import { recordError, SCHEMA_VERSION } from "@/core/diagnostics/Diagnostics";
import { startRrwebRecording, stopRrwebRecording } from "@/core/diagnostics/RrwebRecorder";
import { captureSnapshot, installAutoCapture } from "@/features/diagnostics/models/BuildSnapshot";
import { clearSnapshots, getSnapshot, listSnapshots, subscribeSnapshots } from "@/features/diagnostics/stores/SnapshotStore";

// Capture the options rrweb's `record` is called with, without loading the real library (hermetic).
const { recordMock } = vi.hoisted(() => ({ recordMock: vi.fn() }));
vi.mock("rrweb", () => ({
	record: (options: unknown) => {
		recordMock(options);
		return () => undefined;
	},
}));

interface CapturedRecordOptions {
	emit: (event: unknown, isCheckout?: boolean) => void;
	packFn: (event: { type: number; data: unknown; timestamp: number }) => string;
}

beforeEach(() => {
	recordMock.mockClear();
	stopRrwebRecording();
	useDeveloperModeStore.setState({ developerMode: false });
	return clearSnapshots();
});
afterEach(() => {
	stopRrwebRecording();
	useDeveloperModeStore.setState({ developerMode: false });
	return clearSnapshots();
});

describe("captureSnapshot", () => {
	it("builds a valid persisted snapshot", async () => {
		vi.stubGlobal("location", undefined);
		const snapshot = await captureSnapshot("manual");

		expect(snapshot.id).toBeTruthy();
		expect(snapshot.createdAt).toBeGreaterThan(0);
		expect(snapshot.schemaVersion).toBe(SCHEMA_VERSION);
		expect(snapshot.kind).toBe("manual");
		expect(snapshot.env.route).toBe("");
		expect(snapshot.error).toBeUndefined();

		// It is persisted and retrievable.
		expect(await getSnapshot(snapshot.id)).toEqual(snapshot);
	});

	it.each(["manual", "error"] as const)("redacts the route before persisting %s snapshots", async (kind) => {
		const url = new URL("https://localhost/chat?token=private-token&code=private-code&page=2");
		vi.stubGlobal("location", url);

		const snapshot = await captureSnapshot(kind, kind === "error" ? { message: "boom", source: "uncaught" } : undefined);
		const stored = await getSnapshot(snapshot.id);

		expect(decodeURIComponent(snapshot.env.route)).toBe("/chat?token=[REDACTED]&code=[REDACTED]&page=2");
		expect(stored?.env.route).toBe(snapshot.env.route);
		expect(url.search).toBe("?token=private-token&code=private-code&page=2");
	});

	it("attaches the recorder's rrweb segment while Developer Mode is recording, and nothing otherwise", async () => {
		const withoutRecording = await captureSnapshot("manual");
		expect(withoutRecording.rrweb).toBeUndefined();

		useDeveloperModeStore.setState({ developerMode: true });
		await startRrwebRecording();
		const options = recordMock.mock.calls.at(-1)?.[0] as CapturedRecordOptions | undefined;
		if (!options) {
			throw new Error("record was not called");
		}
		options.emit(options.packFn({ type: 2, data: { node: {} }, timestamp: Date.now() }), true);

		const snapshot = await captureSnapshot("manual");

		expect(snapshot.rrweb).toHaveLength(1);
		expect(await getSnapshot(snapshot.id)).toEqual(snapshot);
	});

	it("includes the supplied error on an error capture", async () => {
		const snapshot = await captureSnapshot("error", { message: "boom", source: "uncaught", stack: "at x" });
		expect(snapshot.kind).toBe("error");
		expect(snapshot.error?.message).toBe("boom");
	});

	it("auto-captures one snapshot when an error is recorded", async () => {
		const teardown = installAutoCapture();
		const changed = new Promise<void>((resolve) => {
			const unsubscribe = subscribeSnapshots(() => {
				unsubscribe();
				resolve();
			});
		});

		recordError({ message: "auto-boom", source: "uncaught", stack: "at y\nat z" });
		await changed;

		const all = await listSnapshots();
		expect(all).toHaveLength(1);
		expect(all[0]?.kind).toBe("error");
		expect(all[0]?.error?.message).toBe("auto-boom");

		teardown();
	});
});
