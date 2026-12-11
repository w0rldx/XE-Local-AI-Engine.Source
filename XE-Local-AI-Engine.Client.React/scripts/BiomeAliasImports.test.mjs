import { runChecked } from "./RunPackageTool.mjs";
import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import test from "node:test";

const RULE = "noRestrictedImports";
const BIOME_ENTRY = createRequire(import.meta.url).resolve("@biomejs/biome/bin/biome");
const SIGNALR = 'import { HubConnectionBuilder } from "@microsoft/signalr";\n';
const CLIMBS = 'import { a } from "../../a";\nimport { b } from "../../../b";\n';
const ALLOWED = 'import { c } from "@/core/c";\nimport { d } from "../d";\nimport { e } from "./e";\n';

// Lints fixtures under the committed biome.json and returns, per file, the 1-based lines the rule flags.
function flaggedLines(files) {
	const root = mkdtempSync(join(tmpdir(), "biome-alias-"));
	try {
		// Without vcs the scratch tree needs no git repository; the linting settings stay as committed.
		const { vcs: _vcs, ...config } = JSON.parse(readFileSync(resolve(process.cwd(), "biome.json"), "utf8"));
		writeFileSync(join(root, "biome.json"), JSON.stringify(config));
		for (const [path, content] of Object.entries(files)) {
			mkdirSync(dirname(join(root, path)), { recursive: true });
			writeFileSync(join(root, path), content);
		}
		// No --only: it would force the rule on where an override turns it off.
		const result = runChecked(process.execPath, [BIOME_ENTRY, "lint", "--max-diagnostics=none", "--reporter=json", "src"], {
			allowedStatuses: [0, 1],
			cwd: root,
		});
		const flagged = Object.fromEntries(Object.keys(files).map((path) => [path, []]));
		for (const diagnostic of JSON.parse(result.stdout).diagnostics) {
			if (diagnostic.category === `lint/style/${RULE}`) {
				flagged[diagnostic.location.path].push(diagnostic.location.start.line);
			}
		}
		return flagged;
	} finally {
		rmSync(root, { recursive: true, force: true });
	}
}

test("a climb of two or more levels is refused in ordinary sources and the hub builder; the alias is not", () => {
	assert.deepEqual(
		flaggedLines({
			"src/features/lab/deep/Climbs.ts": CLIMBS,
			"src/features/lab/deep/Allowed.ts": ALLOWED,
			"src/features/lab/deep/Builder.ts": SIGNALR,
			"src/core/api/signalr/BuildHubConnection.ts": SIGNALR + CLIMBS + ALLOWED,
		}),
		{
			"src/features/lab/deep/Climbs.ts": [1, 2],
			"src/features/lab/deep/Allowed.ts": [],
			"src/features/lab/deep/Builder.ts": [1],
			"src/core/api/signalr/BuildHubConnection.ts": [2, 3],
		},
	);
});
