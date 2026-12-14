/// <reference types="vitest/config" />

import { devtools } from "@tanstack/devtools-vite";
import { tanstackRouter } from "@tanstack/router-plugin/vite";
import viteReact from "@vitejs/plugin-react";
import UnoCSS from "unocss/vite";
import { defineConfig, loadEnv, type Plugin, type ProxyOptions } from "vite";

import signalrProxyPaths from "./config/signalr-proxy-paths.json" with { type: "json" };
import { createFrontendComponentManifestPlugin } from "./scripts/FrontendComponentManifest.mjs";
import aspNetCoreDevelopmentCertificate from "./vite-plugins/aspnetcore-development-certificate.ts";
import tablerDevelopmentBugfix from "./vite-plugins/tabler-development-bugfix.ts";
import fs from "node:fs";
import { createRequire } from "node:module";
import path from "node:path";

// The version shown in the About dialog must match the released artifact without a second hand-maintained constant.
// eng/ReleaseVersion.props is the single source of truth for the .NET assembly version AND `vpk --packVersion`; parse it
// here and compose `VersionPrefix[-VersionSuffix]` (e.g. "0.1.0-rc.1").
function resolveAppVersion(): string {
	const propsPath = path.resolve(import.meta.dirname, "../eng/ReleaseVersion.props");
	const xml = fs.readFileSync(propsPath, "utf8");
	const prefix = xml.match(/<VersionPrefix>([^<]+)<\/VersionPrefix>/)?.[1]?.trim();
	const suffix = xml.match(/<VersionSuffix>([^<]+)<\/VersionSuffix>/)?.[1]?.trim();
	if (!prefix) {
		throw new Error("VersionPrefix not found in eng/ReleaseVersion.props — cannot derive the client app version.");
	}

	return suffix ? `${prefix}-${suffix}` : prefix;
}

// Set it on process.env BEFORE Vite resolves env so it lands in `import.meta.env` (Vite exposes VITE_-prefixed
// process.env vars to the client). `??=` lets CI/release override with an explicit value if ever needed.
process.env.VITE_APP_VERSION ??= resolveAppVersion();
// Keep clean-clone production builds usable without requiring contributors to materialize `.env.template` first.
// The same default is enforced by Environment.ts; setting it here also lets Vite resolve the index.html placeholder.
process.env.VITE_APP_TITLE ??= "XE Local AI Engine";

// Coverage floor — a RATCHET: raise it as coverage grows, never lower it to make a red run green. Kept ~10 points
// under the current actuals (70.5 / 65.3 / 62.3 / 71.2 at the last raise) so ordinary refactors do not trip it.
// Last raised 2026-08-15.
const coverageThresholds =
	process.env.VITEST_COVERAGE_CHECK === "true"
		? {
				branches: 55,
				functions: 52,
				lines: 60,
				statements: 60,
			}
		: undefined;

const defaultProxyTarget = "https://localhost:50722";
const localProxyHosts = new Set(["localhost", "127.0.0.1", "[::1]", "::1"]);
// The palette generator needs only Chroma's light entry plus LCH saturation. Resolving its peer from the package that
// owns it keeps the application bundle from loading Chroma's unrelated color catalogs and generators.
const requireFromColorsGenerator = createRequire(createRequire(import.meta.url).resolve("@mantine/colors-generator"));
const chromaJsRoot = path.dirname(path.dirname(requireFromColorsGenerator.resolve("chroma-js")));
const chromaFacadeId = "virtual:mantine-chroma-generator";
const resolvedChromaFacadeId = `\0${chromaFacadeId}`;
const chromaLightId = `${chromaFacadeId}/light`;
const chromaLchId = `${chromaFacadeId}/lch`;
const chromaSaturateId = `${chromaFacadeId}/saturate`;

function chromaColorsGeneratorPlugin(): Plugin {
	return {
		name: "chroma-colors-generator-light",
		enforce: "pre",
		resolveId(source) {
			switch (source) {
				case "chroma-js":
				case chromaFacadeId:
					return resolvedChromaFacadeId;
				case chromaLightId:
					return path.join(chromaJsRoot, "index.umd.light.js");
				case chromaLchId:
					return path.join(chromaJsRoot, "src/io/lch/index.js");
				case chromaSaturateId:
					return path.join(chromaJsRoot, "src/ops/saturate.js");
				default:
					return null;
			}
		},
		load(id) {
			if (id !== resolvedChromaFacadeId) {
				return null;
			}

			return `
import chroma from "${chromaLightId}";
import "${chromaLchId}";
import "${chromaSaturateId}";

export default chroma;
`;
		},
	};
}

function resolveLocalProxyTarget(value: string | undefined): string {
	const target = new URL(value || defaultProxyTarget);
	if (target.protocol !== "http:" && target.protocol !== "https:") {
		throw new Error("VITE_PROXY_TARGET must use http or https.");
	}

	if (!localProxyHosts.has(target.hostname.toLowerCase())) {
		throw new Error("VITE_PROXY_TARGET must point at a localhost backend.");
	}

	return target.toString().replace(/\/$/, "");
}

const configureLocalProxy: NonNullable<ProxyOptions["configure"]> = (proxy) => {
	proxy.on("proxyReq", (proxyReq, _req, res) => {
		proxyReq.removeHeader("origin");
		// A browser abort must reach the node, or a cancelled turn keeps generating and holds its slot. The proxy's own
		// guard destroys the upstream request only while `res.writableFinished` is false, but over HTTP/2 (Vite serves
		// HTTPS as HTTP/2) a stream reset closes the response with `writableFinished` already true; `writableEnded` stays
		// false until the response really ended. The WebSocket path closes its own socket and is left alone.
		res.on("close", () => {
			if (!res.writableEnded) {
				proxyReq.destroy();
			}
		});
	});
	proxy.on("proxyReqWs", (proxyReq) => proxyReq.removeHeader("origin"));
};

function localProxy(target: string, websocket = false): ProxyOptions {
	return {
		target,
		secure: false,
		changeOrigin: true,
		ws: websocket,
		configure: configureLocalProxy,
	};
}

export default defineConfig(({ command, mode }) => {
	const environment = { ...loadEnv(mode, process.cwd(), ""), ...process.env };
	const proxyTarget = command === "serve" && mode !== "test" ? resolveLocalProxyTarget(environment.VITE_PROXY_TARGET) : undefined;

	return {
		base: "/",
		plugins: [
			chromaColorsGeneratorPlugin(),
			createFrontendComponentManifestPlugin(),
			devtools(),
			// `routeFileIgnorePattern` keeps test files that live beside a route out of the generated tree: without it the
			// generator warns on every build that they export no Route.
			tanstackRouter({ target: "react", autoCodeSplitting: true, routeFileIgnorePattern: "\\.test\\." }),
			viteReact(),
			UnoCSS(),
			aspNetCoreDevelopmentCertificate({ certificateName: "c0re.client.react.web" }),
			tablerDevelopmentBugfix(),
		],
		// Production builds intentionally emit no source maps: nothing consumes them and the host would serve them
		// anonymously. To symbolicate a stack, rebuild the tag locally with `vite build --sourcemap`.
		build: {
			rolldownOptions: {
				output: {
					codeSplitting: {
						groups: [
							// Vite's preload helper is a dependency of monaco's own lazy grammars, so the monaco group below would pull
							// it in (includeDependenciesRecursively) and every app chunk would statically import, and index.html
							// modulepreload, the 3 MB editor. The higher priority claims the helper first; CheckBundleBudget fails if
							// index.html preloads a lazy asset again.
							{ name: "preload-helper", test: /vite[\\/]preload-helper/, priority: 1 },
							// At 50 shared entries the Mantine chunk combines startup imports without pulling route-only controls
							// or their dependencies into the first page. Grouping all of Mantine would preload them.
							{
								name: "mantine",
								test: /node_modules[\\/]@mantine[\\/](core|hooks)[\\/]/,
								minShareCount: 50,
								includeDependenciesRecursively: false,
							},
							// Everything from monaco-editor (core + the lazily-loaded Monarch grammars) lands in ONE chunk named
							// `monaco-editor-*`, which is only fetched when CodeEditor first mounts. `scripts/CheckBundleBudget.mjs`
							// measures that name (plus the editor worker) under `lazyEditorJavaScriptBytes` instead of the app budget.
							// `dompurify` joins it: the monaco-editor patch (pnpm-workspace.yaml) swaps Monaco's vendored sanitizer for it.
							{ name: "monaco-editor", test: /node_modules[\\/](monaco-editor|dompurify)[\\/]/ },
							// `three` likewise lands in ONE `three-*` chunk, fetched only when BenchmarkSceneViewer first mounts, and is
							// measured under `lazySceneViewerJavaScriptBytes`.
							{ name: "three", test: /node_modules[\\/]three[\\/]/ },
						],
					},
				},
			},
		},
		optimizeDeps: {
			exclude: ["chroma-js"],
		},
		resolve: {
			alias: [
				{
					find: "@",
					replacement: path.resolve(import.meta.dirname, "./src"),
				},
			],
		},
		server: proxyTarget
			? {
					proxy: {
						// SignalR hubs need the WebSocket upgrade proxied (ws: true); each more-specific hub path MUST come
						// before the generic "/api" entry or Vite matches "/api" first and the upgrade falls through as
						// plain HTTP. A hub missing here connects via the ws:false "/api" entry, whose mishandled upgrade
						// attempts wedge Vite's WebSocket proxy and stall the other (correctly-proxied) hubs too — so EVERY
						// hub mapped in Program.cs (LocalApiRoutes) must be listed. Keep this set in sync with MapHub<…>.
						...Object.fromEntries(signalrProxyPaths.map((hubPath) => [hubPath, localProxy(proxyTarget, true)])),
						"/api": localProxy(proxyTarget),
						"/openapi": {
							target: proxyTarget,
							secure: false,
							changeOrigin: true,
						},
					},
				}
			: undefined,
		test: {
			include: ["src/**/*.test.{ts,tsx}"],
			exclude: ["node_modules/**", "dist/**"],
			// Raised from the 5s default because several store-hydration tests must re-import a component graph
			// per test (`vi.resetModules()` + `await import(...)`) to exercise the read-localStorage-at-module-init
			// path — see ChatSamplingOptionsDialog.test.tsx and NodeSettings.sampling.test.tsx. That import pays a
			// cold transform + evaluation of Mantine, @tabler/icons-react, react-i18next and the feature graph, and
			// it is charged to the test's own timeout. It costs ~2s on an idle box but the packaging run executes
			// 200+ files with coverage across parallel workers, where it intermittently exceeded 5s and failed the
			// tester build on a timeout unrelated to the assertion. 20s still catches a genuinely hung test.
			testTimeout: 20_000,
			// Pins the ICU default locale. Without it the suite passes only on an en-US machine — see
			// src/test/PinLocale.ts for the failure this prevents on a non-en-US packaging box.
			// NoNetwork.ts replaces the suite-wide MSW server that used to sit here: it stubs fetch,
			// XMLHttpRequest, WebSocket and node:http/https to fail, so a request no test stubbed still fails loudly
			// instead of hitting the network. The files that stub HTTP routes install MSW themselves with
			// `setupMswServer()` (src/test/UseMswServer.ts), so the rest no longer pay for it.
			// Cleanup.ts unmounts every React tree a test mounted; without globals RTL never registers its own
			// afterEach(cleanup), so mounted components used to survive into the next test — see src/test/Cleanup.ts.
			// JsdomBlobStream.ts adds the `stream()` jsdom's Blob lacks; Node's Response misreads such a body without it — see that file.
			//
			// src/i18n.ts is FIRST: importing it initialises the app's own i18next instance and registers it as
			// react-i18next's default, so every test file — not just the ones that render through
			// `renderWithProviders` — resolves `t(key, default)` against the real `en` bundle. Without it,
			// react-i18next's uninitialised fallback echoes the in-code `defaultValue` verbatim and never
			// interpolates, so 76 files with a hand-rolled wrapper asserted strings the operator never sees: a
			// green test over a stale default, a raw key, or a literal `{{count}}`. One init for the suite closes
			// that whole class. It costs no network: `detection.order` is `["localStorage"]` only. The `en` bundle is a
			// lazy chunk, so src/test/AwaitI18n.ts (second) waits for it before any test file runs.
			// Side effect worth knowing: the language detector's `cacheUserLanguage` writes `i18nextLng` into
			// localStorage during `init()`. Production DEPENDS on that cache (UserLanguageStore seeds itself from
			// `i18nextLng`), so it is not disabled here; the one test that asserts an empty localStorage clears it
			// in its own `beforeEach` — see src/core/ui/stores/PendingComposerTextStore.test.ts.
			setupFiles: [
				"src/i18n.ts",
				"src/test/AwaitI18n.ts",
				"src/test/PinLocale.ts",
				"src/test/Cleanup.ts",
				"src/test/NoNetwork.ts",
				"src/test/JsdomBlobStream.ts",
			],
			// Undoes `vi.spyOn` before each test, so a spy a test forgot to restore (console, Date, a module export)
			// cannot silently stay installed for the rest of the file.
			restoreMocks: true,
			// Undoes `vi.stubEnv`, so an env override leaks no further than the test that set it.
			unstubEnvs: true,
			// Undoes `vi.stubGlobal`, so a replaced global (matchMedia, ResizeObserver, crypto) is not inherited.
			unstubGlobals: true,
			coverage: {
				provider: "v8",
				reportsDirectory: "coverage/vitest",
				reporter: ["text", "html", "json-summary", "lcov"],
				include: ["src/**/*.{ts,tsx}"],
				exclude: [
					"src/**/*.test.{ts,tsx}",
					"src/**/*.d.ts",
					"src/routeTree.gen.ts",
					"src/core/api/generated/**",
					"src/locales/**",
					"src/features/modelLab/locales/**",
					"src/test/**",
				],
				thresholds: coverageThresholds,
			},
		},
	};
});
