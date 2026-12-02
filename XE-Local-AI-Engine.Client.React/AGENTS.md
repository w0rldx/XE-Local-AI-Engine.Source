# AGENTS.md — React client

Frontend-only rules. The root [`AGENTS.md`](../AGENTS.md) holds the working rules, the backend gate and the
runtime commands; the full frontend conventions are in
[`docs/wiki/16-code-conventions.md`](../docs/wiki/16-code-conventions.md) and
[`docs/wiki/10-react-client.md`](../docs/wiki/10-react-client.md).

## Validation

Run from this directory; `dotnet tool restore --tool-manifest ../dotnet-tools.json` once first.

```bash
pnpm install --frozen-lockfile
../scripts/run-gate-lane.sh frontend   # acceptance: licenses + OpenAPI breaking-change gate + validate + coverage + tooling tests + production bundle
```

- The wrapper runs `pnpm run acceptance` under the build lock (vitest's timing assertions fail when a backend gate
  runs beside it) and records a lane row in the gate history, which `scripts/squash-guard.sh` requires.
  Its first step, `node:check` (`scripts/CheckNodeMajor.mjs`, whose header documents the override), fails on a Node
  major other than CI's `client-react` job. Its second, `licenses:check`, regenerates the license manifest (frontend
  and backend packages) and fails when it differs from the index, so a package bump anywhere in the repository reds
  here as it does in CI; it needs the restored dotnet tools. Its third, `openapi:breaking`, runs
  `python3 ../scripts/openapi-breaking-check.py` and needs `python3` on PATH (a shell with only `py` or `python` fails).
- `acceptance` needs no network once packages are cached: `licenses:check` restores without the NuGet audit, so it
  works offline. The vulnerability audit stays outside it because it queries the registry on every run.
- `pnpm run build` remains a checked standalone build (lint + production bundle). The acceptance gate runs lint
  once through `validate`; `build:bundle` is its already-validated bundling step, including licenses and size checks.
- Use `pnpm run validate`, `pnpm run test:coverage:check` and `pnpm run test:tooling` independently while iterating.
- `pnpm run lint` is the typecheck (`tsc --noEmit` + Biome + Stylelint + the `currentTarget` guard).
- After a backend contract change: `pnpm run openapi:check` regenerates the hey-api client and fails on drift.
  Commit the regenerated `openapi/` and `src/core/api/generated/`; never hand-edit them. Against a running
  desktop backend: `OPENAPI_SPEC_URL=<spec-url> pnpm run openapi:check:live`; the repo-root
  `scripts/openapi-live-check.sh` starts an isolated host itself and builds it in Release first unless
  `OPENAPI_LIVE_SKIP_BUILD=1`.
- After a dependency change: `pnpm audit --prod --audit-level=high` (CI's last `client-react` step; `acceptance`
  already ran `licenses:check`); on dependency-update branches `pnpm run dependencies:refresh`.
- Knip and dependency-cruiser are no-growth baselines. Fix the code, do not widen the baseline without saying so.
- `pnpm run doctor` (react-doctor) and `pnpm run spellCheck` are advisory, not gates.
- E2E (`scripts/run-e2e-local.sh`, from the repo root) is ask-gated unless the task targets E2E behavior.

## Conventions

- Feature folders under `src/features/<feature>/`; shared code under `src/core/`.
- Data layer is the generated hey-api client only; no hand-written axios calls. Server state lives in TanStack
  Query and is never mirrored into a store; Zustand holds UI-only state with atomic selectors (no `useShallow`).
- Push first: live server state arrives over a SignalR hub, the GET hydrates once. A `refetchInterval` is a bounded
  fallback with a comment naming its reason (sampled value, hub degraded, active job without a hub, or a page-scoped
  no-hub view at 5 s or slower); beside a live hub at most a floor of 60 s or slower, and app-wide only for a
  sampled value or a hub's own fallback and floor.
- Forms are manual: Mantine + `useState` + Zod on submit. No form library.
- A value whose positions carry different meanings gets a name: an object type or interface with named fields
  (`{ key, fallback }`, `{ a, b }`), not a positional tuple. What stays allowed is the tuple a library or idiom
  fixes: `[key, value]` entries fed to `new Map(...)` or `Object.fromEntries`, taking apart a returned tuple
  (`Object.entries`, `Map` iteration), TanStack Query keys, `as const` literal lists, `it.each` test tables,
  `useState`-style hook returns, and a fixed-length list of same-kind values (a 3D vector, IPv4 octets).
- UnoCSS stays on `presetWind3()`, never wind4; the comment in `uno.config.ts` says why.
- User-facing strings go through react-i18next keys. Adding a language: [`docs/translating.md`](../docs/translating.md).
- German strings use the formal "Sie" form.
- A user-tunable parameter ships with a help card: `FieldInfo`/`FieldWithInfo`
  (`src/core/ui/components/FieldInfo/FieldInfo.tsx`) at the end of its label line, with an en + de text saying what it
  does, what raising or lowering it changes, a typical value and when to change it.
- Some lint suppressions are load-bearing (the SignalR hub hooks and chat adapters; listed in wiki 16). Do not "fix" them.
- An `await import()` inside `it()` counts against `testTimeout`; hoist imports.
- i18n is initialised suite-wide: `src/i18n.ts` is the first vitest `setupFiles` entry, so every test file — hand-rolled
  wrapper or not — resolves `t()` against the shipped `en` bundle. Assert the bundle string the operator sees, never the
  in-code `defaultValue`; `scripts/CheckI18nDefaults.mjs` fails lint on a drifted or missing default, and on a bare
  string literal passed as the `apiErrorMessage` fallback or as a `toast.<type>` message.
  The `"New conversation"` literal in `Chat.tsx` stays untranslated (persisted, compared by exact string).
- `src/locales/*.json` are kept sorted by key (`pnpm run locales:sort`, `scripts/SortLocales.mjs`); its `--check`
  runs in `lint`, so `acceptance` fails on an unsorted file. On a merge conflict in a locale file, take either side,
  re-add the missing keys, and re-run the sort; never hand-merge. `../scripts/regen-after-merge.sh` re-runs the sort
  with the client and license generators and stages their output. Both bundles are lazy chunks: `src/i18n.ts` exports
  `i18nReady`, `Main.tsx` holds the first render on it and the vitest setup awaits it.
- Dependency decisions that look like dead weight but are not: `recharts` is a required peer of `@mantine/charts`.
