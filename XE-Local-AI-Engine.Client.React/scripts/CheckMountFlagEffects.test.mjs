import { findMountFlagEffects, findMountFlagsInSource } from "./CheckMountFlagEffects.mjs";
import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

const refs = (source) => findMountFlagsInSource("Fixture.tsx", source).map((flag) => flag.ref);

test("flags a ref set in setup and reset in cleanup, whatever the deps, hook or polarity", () => {
	assert.deepEqual(
		refs(`
			useEffect(() => {
				mountedRef.current = true;
				return () => {
					mountedRef.current = false;
				};
			}, []);
			useEffect(() => {
				cancelledRef.current = false;
				const unsubscribe = subscribe();
				connect();
				return () => {
					cancelledRef.current = true;
					unsubscribe();
				};
			}, [connect]);
			React.useLayoutEffect(function () {
				ready.current = true;
				return () => (ready.current = false);
			});
		`),
		["mountedRef", "cancelledRef", "ready"],
	);
});

test("spares writes that are not a setup/cleanup boolean pair", () => {
	assert.deepEqual(
		refs(`
			useEffect(() => {
				const lifetime = new AbortController();
				lifetimeRef.current = lifetime;
				return () => lifetime.abort();
			}, []);
			useEffect(() => {
				return () => {
					generationRef.current += 1;
					disposedRef.current = true;
				};
			}, []);
			useEffect(() => {
				const unsubscribe = subscribe({ onStatus: () => { connectedRef.current = true; } });
				return () => {
					unsubscribe();
					later(() => { connectedRef.current = false; });
				};
			}, []);
			useEffect(() => {
				sameRef.current = true;
				return () => {
					sameRef.current = true;
				};
			}, []);
			useMemo(() => {
				otherRef.current = true;
				return () => {
					otherRef.current = false;
				};
			}, []);
		`),
		[],
	);
});

function writeSources(context, files) {
	const root = mkdtempSync(join(tmpdir(), "xe-mount-flag-"));
	context.after(() => rmSync(root, { recursive: true, force: true }));
	for (const [path, content] of Object.entries(files)) {
		mkdirSync(join(root, path, ".."), { recursive: true });
		writeFileSync(join(root, path), content);
	}
	return root;
}

const mountFlag = "useEffect(() => { flag.current = true; return () => { flag.current = false; }; }, []);\n";

test("reports unlisted flags with their line, spares tests and listed flags, and reports stale entries", (context) => {
	const root = writeSources(context, {
		"src/features/a/useA.ts": `// first line\n${mountFlag}`,
		"src/features/b/B.tsx": mountFlag,
		"src/features/c/useC.test.ts": mountFlag,
	});
	const allowed = new Map([
		["src/features/b/B.tsx#flag", "reason"],
		["src/features/gone/Gone.tsx#flag", "reason"],
	]);

	assert.deepEqual(findMountFlagEffects(root, allowed), [
		"src/features/a/useA.ts#flag (line 2)",
		"src/features/gone/Gone.tsx#flag (stale allowlist entry)",
	]);
});

test("the real source tree has no mount flag outside the allowlist", () => {
	assert.deepEqual(findMountFlagEffects(), []);
});
