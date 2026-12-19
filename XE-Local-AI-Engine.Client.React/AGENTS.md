# AGENTS.md — React client

<!-- bmad:context -->
<!-- Verified 2026-12-19 against d2c40bac0a009d8c6908dce35dc45daa5ada5dca. Refresh replaces this block. Keep manual additions outside the markers. -->

## React client

This Vite SPA manages the local node. The [root guide](../AGENTS.md) governs repository policy, runtime,
backend checks and live runners. See [wiki 10](../docs/wiki/10-react-client.md) for architecture and
[wiki 16](../docs/wiki/16-code-conventions.md) for conventions and required lint suppressions.

## Where things are

- Put feature code in `src/features/<feature>/` and shared code in `src/core/`.
- For a new language follow [the translation guide](../docs/translating.md), including the Model Lab bundle.

## Running and verifying

### Validation

- From this directory first run `dotnet tool restore --tool-manifest ../dotnet-tools.json` once.
  Follow [root Validation](../AGENTS.md#validation) for frozen install, locked acceptance and contract regeneration.
  Provide the .NET 8 runtime for license tools and `python3` on PATH for `../scripts/openapi-breaking-check.py`.
- Keep `pnpm run acceptance` under the build lock. Concurrent backend work can break Vitest timing assertions.
  The wrapper records the result for the squash guard and refuses `XE_ALLOW_NODE_DRIFT`.
  The override in `scripts/CheckNodeMajor.mjs` applies to bare acceptance and supplies no CI evidence.
- Expect `node:check`, `licenses:check` and `openapi:breaking` first. License checks regenerate the frontend and
  NuGet license manifest and fail on drift, even for backend-only bumps. Cached packages allow offline
  acceptance because restore skips NuGet audit. Keep the network audit separate.
- Run `pnpm run validate`, `pnpm run test:coverage:check` and `pnpm run test:tooling` individually while iterating.
  Acceptance runs these before `build:bundle` (Vite, licenses and size checks).
- Use `pnpm run lint` for `tsc --noEmit`, Biome, Stylelint and guards including `currentTarget`.
  `pnpm run build` runs lint then bundles. Acceptance lints once through `validate`.
- Check a running desktop backend with `OPENAPI_SPEC_URL=<spec-url> pnpm run openapi:check:live`.
  From root, `scripts/openapi-live-check.sh` builds Release and starts an isolated host for comparison.
  `OPENAPI_LIVE_SKIP_BUILD=1` reuses existing binaries. Regenerate `openapi/v1.json` and `src/core/api/generated/` together.
- Run `pnpm audit --prod --audit-level=high` after dependency changes and `pnpm run dependencies:refresh` on
  dependency-update branches. Keep Knip and dependency-cruiser baselines from growing.
  Fix the code and disclose any widening.
  Treat `pnpm run doctor` and `pnpm run spellCheck` as advisory.

## Conventions that differ from defaults

### Conventions

- Use generated hey-api operations for REST, including multipart uploads and blobs. Never add handwritten
  Axios calls. Leave the two pre-host vault unlock calls in `src/core/auth/api/NodeAuthApi.ts` outside the spec.
- Never mirror TanStack Query server state into a store. Use Zustand only for UI state with atomic selectors.
  Never use `useShallow`.
- Hydrate once by GET and push updates over SignalR. Comment each `refetchInterval` with its reason.
  Allow sampled values, a degraded hub fallback, active jobs without a hub or a page-only view without a hub
  (5 seconds or slower for that view). Alongside a live hub allow only a safety poll every 60 seconds or slower.
  Limit app-wide polling to sampled values or the hub’s own fallback and safety poll.
- Use controlled Mantine inputs, `useState` and Zod on submit. Keep forms free of form libraries.
- Give mixed-meaning positions named object or interface fields. Keep tuples for Map and `Object.fromEntries`
  entries, destructuring returned tuples, TanStack Query keys, `as const` lists, `it.each` tables, hook returns and
  fixed-length lists of one kind such as vectors or IPv4 octets.
- Keep UnoCSS on `presetWind3()` per `uno.config.ts`. Never switch to Wind4.
- Preserve wiki 16’s SignalR hook and chat adapter suppressions.
- Use react-i18next keys and formal German “Sie”. End each tunable parameter’s label with `FieldInfo` or
  `FieldWithInfo` from `src/core/ui/components/FieldInfo/FieldInfo.tsx`. Explain purpose, effects of raising
  and lowering, a typical value and when to change it in English and German.

## Known pitfalls

- Check the Git index when `licenses:check` or `openapi:check` reports drift. Both compare generated files to it.
- Hoist imports out of `it()` because `await import()` uses the test timeout.
- Assert the shipped English text, never `defaultValue`. Vitest loads `src/i18n.ts` first and awaits `i18nReady`
  like `src/Main.tsx`. Keep both language bundles lazy. Leave the persisted `"New conversation"` in `Chat.tsx`
  untranslated because comparisons use the exact title.
- Fix missing literal English keys, mismatched supplied defaults and bare strings in `apiErrorMessage` fallbacks
  or toast messages flagged by `scripts/CheckI18nDefaults.mjs`.
- Sort `src/locales/*.json` and `src/features/modelLab/locales/*.json` with `pnpm run locales:sort`.
  Lint checks `scripts/SortLocales.mjs --check`. On conflicts take either side, restore missing keys and sort.
  Never hand-merge. `../scripts/regen-after-merge.sh` sorts both, regenerates the client and licenses and stages
  those outputs and app locales only. Use a private index first in shared worktrees.
- Retain `recharts` as a required peer of `@mantine/charts`.

<!-- /bmad:context -->
