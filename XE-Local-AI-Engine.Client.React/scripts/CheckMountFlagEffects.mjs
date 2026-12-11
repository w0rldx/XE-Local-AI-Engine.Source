// Fails the build on a mount flag: a ref an effect sets to one boolean in its setup and to the opposite in its
// cleanup. Such a flag only guards state writes React 19 already drops after unmount, and StrictMode's setup-cleanup-
// setup replay resets it under a still-pending continuation. Cancel through an AbortController made in the setup, or
// bump a generation counter in the cleanup, instead. The deps do not matter: `[]` and `[connect]` alike.
// Assignments inside a callback the setup or cleanup creates are not the effect's own and are not counted.

import { readdirSync, readFileSync } from "node:fs";
import { dirname, join, relative, resolve, sep } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";

const scriptDirectory = dirname(fileURLToPath(import.meta.url));
const frontendRoot = resolve(scriptDirectory, "..");
const EFFECT_HOOKS = new Set(["useEffect", "useLayoutEffect", "useInsertionEffect"]);

// `<file>#<ref>` -> why this mount flag stays. An entry needs a reason a reviewer accepts.
const ALLOWED = new Map([
	[
		"src/core/auth/pages/VaultUnlock.tsx#unmounted",
		"Stops the waitForUnlockedHost polling loop, a side effect, not a state write; predates the guard and awaits its " +
			"own AbortController rework.",
	],
	[
		"src/features/chat/components/ChatSamplingOptionsDialog.tsx#ready",
		"A mount gate, not an unmount guard: it drops the spurious onChange Mantine's controlled inputs emit while the " +
			"dialog opens, so opening it never writes an override.",
	],
]);

const isFunction = (node) => node !== undefined && (ts.isArrowFunction(node) || ts.isFunctionExpression(node));

function effectCallback(call) {
	const callee = call.expression;
	const name = ts.isIdentifier(callee) ? callee.text : ts.isPropertyAccessExpression(callee) ? callee.name.text : "";
	return EFFECT_HOOKS.has(name) && isFunction(call.arguments[0]) ? call.arguments[0] : undefined;
}

// The function's own statements, nested callbacks excluded: `visit` sees every node outside them.
function walkOwnBody(fn, visit) {
	const walk = (node) => {
		visit(node);
		if (!isFunction(node) && !ts.isFunctionDeclaration(node)) {
			ts.forEachChild(node, walk);
		}
	};
	walk(fn.body);
}

// `x.current = true|false` -> [refText, value, node].
function booleanRefWrite(node, sourceFile) {
	if (
		!ts.isBinaryExpression(node) ||
		node.operatorToken.kind !== ts.SyntaxKind.EqualsToken ||
		!ts.isPropertyAccessExpression(node.left) ||
		node.left.name.text !== "current"
	) {
		return undefined;
	}
	const kind = node.right.kind;
	if (kind !== ts.SyntaxKind.TrueKeyword && kind !== ts.SyntaxKind.FalseKeyword) {
		return undefined;
	}
	return { ref: node.left.expression.getText(sourceFile), value: kind === ts.SyntaxKind.TrueKeyword, node };
}

/** `{ ref, line }` for every mount flag in one source text. */
export function findMountFlagsInSource(fileName, text) {
	const sourceFile = ts.createSourceFile(fileName, text, ts.ScriptTarget.Latest, true);
	const flags = [];
	const visitCalls = (node) => {
		const setup = ts.isCallExpression(node) ? effectCallback(node) : undefined;
		if (setup !== undefined && ts.isBlock(setup.body)) {
			const setupWrites = [];
			const cleanups = [];
			walkOwnBody(setup, (child) => {
				const write = booleanRefWrite(child, sourceFile);
				if (write !== undefined) {
					setupWrites.push(write);
				}
				if (ts.isReturnStatement(child) && isFunction(child.expression)) {
					cleanups.push(child.expression);
				}
			});
			for (const cleanup of cleanups) {
				const cleanupWrites = [];
				walkOwnBody(cleanup, (child) => {
					const write = booleanRefWrite(child, sourceFile);
					if (write !== undefined) {
						cleanupWrites.push(write);
					}
				});
				for (const write of cleanupWrites) {
					if (setupWrites.some((set) => set.ref === write.ref && set.value !== write.value)) {
						const line = sourceFile.getLineAndCharacterOfPosition(write.node.getStart(sourceFile)).line + 1;
						flags.push({ ref: write.ref, line });
					}
				}
			}
		}
		ts.forEachChild(node, visitCalls);
	};
	visitCalls(sourceFile);
	return flags;
}

/**
 * Mount flags under `root/src` the allowlist does not name, as `<file>#<ref> (line N)`, then allowlist entries that
 * no longer match a flag (the list only shrinks).
 */
export function findMountFlagEffects(root = frontendRoot, allowed = ALLOWED) {
	const found = readdirSync(resolve(root, "src"), { recursive: true, withFileTypes: true })
		.filter((entry) => entry.isFile() && /\.tsx?$/.test(entry.name) && !/\.test\.tsx?$/.test(entry.name))
		.map((entry) => relative(root, join(entry.parentPath, entry.name)).split(sep).join("/"))
		.sort()
		.flatMap((file) =>
			findMountFlagsInSource(file, readFileSync(resolve(root, file), "utf8")).map((flag) => ({
				key: `${file}#${flag.ref}`,
				line: flag.line,
			})),
		);
	const keys = new Set(found.map((flag) => flag.key));
	return [
		...found.filter((flag) => !allowed.has(flag.key)).map((flag) => `${flag.key} (line ${flag.line})`),
		...[...allowed.keys()].filter((key) => !keys.has(key)).map((key) => `${key} (stale allowlist entry)`),
	];
}

const isMain = process.argv[1] && fileURLToPath(import.meta.url) === resolve(process.argv[1]);
if (isMain) {
	const flags = findMountFlagEffects();
	if (flags.length > 0) {
		process.stderr.write(
			"Effects set these refs to a boolean in setup and to its opposite in cleanup (a mount flag). Cancel with an " +
				"AbortController made in the setup or a generation counter bumped in the cleanup; see scripts/CheckMountFlagEffects.mjs:\n" +
				`${flags.map((flag) => `  ${flag}`).join("\n")}\n`,
		);
		process.exitCode = 1;
	} else {
		process.stdout.write("No effect uses a mount-flag ref.\n");
	}
}
