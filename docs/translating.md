# Translating the app to a new language

The React management UI uses [i18next](https://www.i18next.com/) and `react-i18next`.
A new language needs translations, registration in the app and Model Lab loaders, a menu entry and test coverage.

Today the app ships `en` (English, the source/fallback) and `de` (German). This guide walks
through adding a third; the same steps apply to any locale.

All paths below are relative to `XE-Local-AI-Engine.Client.React/`.

## How i18n is wired

- **`src/locales/en.json`** — the **source of truth**. The app loads this lazy fallback alongside the selected
  locale. `i18nReady` must resolve before first render. A missing translation falls back to English.
  If English fails to load, the app shows the startup error screen.
  Count sections and leaf strings in the current bundle from `XE-Local-AI-Engine.Client.React/`.

  ```bash
  # top-level sections
  python3 -c "import json;print(len(json.load(open('src/locales/en.json'))))"
  # leaf strings
  python3 -c "import json;d=json.load(open('src/locales/en.json'))
  f=lambda o: sum(map(f,o.values())) if isinstance(o,dict) else 1
  print(f(d))"
  ```
- **`src/locales/<code>.json`** — every other locale. These are **lazy-loaded**: each is code-split
  into its own chunk and fetched on demand the first time that language is selected, so users
  never download a language they won't render. This is why non-English locales must be
  registered in `src/i18n.ts` (step 2) — that map is how the loader finds the chunk.
- **`src/core/locales/models/LanguageMenuData.ts`** — the list that populates the in-app language
  picker. A locale that isn't here is unreachable from the UI even if its JSON exists.
- The language detector reads `i18nextLng` from `localStorage` and falls back to English.

## Steps to add a language

Example: adding Spanish (`es`).

### 1. Create the locale file

Copy `src/locales/en.json` to `src/locales/es.json` and translate **every value**, leaving
**every key unchanged**. Preserve the nesting. The parity tests check paths and lint checks key order.
Run `pnpm run locales:sort` after editing the app or Model Lab bundles.

Rules that will bite you if ignored:

- **Never translate a key**, only its value. `"send": "Send"` → `"send": "Enviar"`.
- **Preserve interpolation placeholders verbatim.** `"pulling": "Pulling {{model}}"` →
  `"pulling": "Descargando {{model}}"`. The `{{model}}` token must survive untouched or the
  runtime value won't substitute.
- **Don't add HTML or escape characters.** React escapes text at render time and i18next
  escaping is deliberately off (`escapeValue: false`), so a literal `&` or `/` is fine and
  should stay literal — do not write `&amp;` or `&#x2F;`.
- Keep plural/format tokens (`{{count}}`, ICU-style braces) exactly as they appear in `en`.

### 2. Register the lazy chunk — `src/i18n.ts`

Add the locale to the `lazyLocales` map so the loader can fetch its chunk:

```ts
const lazyLocales: Record<string, () => Promise<{ default: unknown }>> = {
	de: () => import("./locales/de.json"),
	en: () => import("./locales/en.json"),
	es: () => import("./locales/es.json"), // ← add
};
```

### 3. Add it to the language picker — `src/core/locales/models/LanguageMenuData.ts`

```ts
export const languageData: ILanguageItem[] = [
	{ id: 1, icon: "🇬🇧", text: "English", value: "en" },
	{ id: 2, icon: "🇩🇪", text: "Deutsch", value: "de" },
	{ id: 3, icon: "🇪🇸", text: "Español", value: "es" }, // ← add
];
```

- `value` is the locale code and **must match** the `lazyLocales` key and the JSON filename.
- `text` is the language's **endonym** — its name in that language itself (`Español`, not
  `Spanish`).
- `icon` is an optional flag emoji.

This wires up the app. Register the Model Lab bundle separately below.

## Strings outside `src/locales`

Model Lab loads `src/features/modelLab/locales/model-lab-<code>.json` with its route. Add the file and
register it in `bundles` in `src/features/modelLab/models/ModelLabStrings.ts`. Extend `loadModelLabStrings`
to select the new language by base code and keep English as fallback. Extend `ModelLabStrings.test.ts`
to check loading and parity. German has extra operation headings under `pages.modelLab.architecture.opLabel`.
English uses descriptor labels.

## Keeping locales in sync (key parity)

Structural parity — every locale having the **same set of key paths** as `en` — is enforced by
Vitest so a missing or orphaned key fails the suite instead of silently rendering the English
fallback:

- `src/I18n.test.ts` — full key-path parity against `en`.
- `src/features/app-update/I18nParity.test.ts` and
  `src/features/diagnostics/components/DiagnosticsI18n.test.ts` — section-scoped parity.

**These cover your new locale automatically — no test edit needed.** All three discover every
`src/locales/*.json` file at run time (via `src/test/Locales.ts`) and check each one against
`en`, so the moment you add `es.json` it is held to full parity, and any later key added to `en`
is forced into `es` too.

The fastest way to find gaps while translating: any key you leave out of `es.json` still
renders — as English — so a visual pass won't catch omissions. `pnpm run test` will name every
missing key.

## Validate

From `XE-Local-AI-Engine.Client.React/`:

```bash
pnpm run lint            # typecheck + lint (this is the real typecheck gate)
pnpm run test            # runs the i18n parity tests
pnpm run build           # confirms the new lazy chunk splits cleanly
```

All three must be green. See [`CONTRIBUTING.md`](../CONTRIBUTING.md#validating-your-change) for
the full gate list.

## Scope note

This covers the **React UI**, which is where all user-facing text lives. Backend strings, model
names, and AI-generated content are not part of the locale files and are out of scope for a
translation contribution.
