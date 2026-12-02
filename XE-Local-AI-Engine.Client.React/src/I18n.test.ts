// @vitest-environment jsdom
//
// jsdom for the `<html lang>` block at the bottom; the rest of this file is environment-agnostic.

import i18next, { createInstance } from "i18next";
import { afterAll, describe, expect, it } from "vitest";

import en from "@/locales/en.json";
import { nonEnglishLocales } from "@/test/Locales";

// Regression for the toast HTML-entity bug: i18next core defaults `interpolation.escapeValue` to true, which
// HTML-escapes interpolated values ("&" -> "&amp;"; before i18next 27 also "/" -> "&#x2F;") and made model names print
// the literal entity in Mantine toasts. The app sets `escapeValue: false` in src/i18n.ts (React escapes text nodes at
// render, so it stays XSS-safe). The positive case goes through the app's own instance, which vitest setup initialises
// from src/i18n.ts, so it fails if that option is lost; the negative control shows a default instance still escapes.
const modelName = "hf.co/unsloth/R&D-model";
const timedOutKey = "pages.loadedModels.llamaCpp.ejectOutcome.timedOutStillBusy";

describe("i18n interpolation escaping", () => {
	it("does not HTML-escape interpolated values in the app's instance", () => {
		const result = i18next.t(timedOutKey, { modelName });

		expect(result).toBe(en.pages.loadedModels.llamaCpp.ejectOutcome.timedOutStillBusy.replace("{{modelName}}", modelName));
		expect(result).not.toContain("&amp;");
	});

	it("would escape the ampersand with the i18next default (documents the bug we disabled)", async () => {
		const instance = createInstance({ lng: "en", resources: { en: { translation: { greeting: "Pulling {{model}}" } } } });
		await instance.init();

		// Since i18next 27 the default escape leaves "/" alone, so the ampersand is the character that still shows it.
		expect(instance.t("greeting", { model: modelName })).toBe("Pulling hf.co/unsloth/R&amp;D-model");
	});
});

// Collects every leaf-key dotted path of a nested translation resource. Leaves are non-object values (string / number);
// arrays are treated as leaves. Used to assert the en and de locales are structurally identical (same keys, not just
// the same count), which guards against an orphaned key surviving in only one locale.
function collectKeyPaths(node: unknown, prefix = ""): string[] {
	if (node === null || typeof node !== "object" || Array.isArray(node)) {
		return [prefix];
	}
	const paths: string[] = [];
	for (const [key, value] of Object.entries(node as Record<string, unknown>)) {
		paths.push(...collectKeyPaths(value, prefix ? `${prefix}.${key}` : key));
	}
	return paths;
}

describe("i18n locale parity", () => {
	const enKeys = collectKeyPaths(en).sort();

	it("discovers at least one non-English locale to check", () => {
		// Guards against the glob silently matching nothing (e.g. a moved locales dir), which would make
		// every parity assertion below vacuously pass.
		expect(nonEnglishLocales.length).toBeGreaterThan(0);
	});

	it.each(nonEnglishLocales)("has an identical set of translation keys in en and $code", ({ resource }) => {
		expect(collectKeyPaths(resource).sort()).toEqual(enKeys);
	});

	it.each([{ code: "en", resource: en as unknown as Record<string, unknown> }, ...nonEnglishLocales])(
		"has no orphaned approved-image keys in $code",
		({ resource }) => {
			expect(collectKeyPaths(resource).some((key) => key.includes("approvedImages"))).toBe(false);
		},
	);
});

// index.html ships a static lang="en", so before this a German session was announced to screen readers — and
// hyphenated, and offered to translation tooling — as English. src/i18n.ts is the app's own instance and is
// imported by vitest setup, so asserting through it exercises the real wiring, not a stand-in.
// `en` is a lazy chunk like every other locale; src/test/AwaitI18n.ts holds the suite until it has landed, as Main.tsx
// holds the first render. Without that wait the first synchronous `t()` of a file reads the raw key.
describe("i18n lazy fallback bundle", () => {
	it("has the en bundle loaded before the first test runs", () => {
		expect(i18next.hasResourceBundle("en", "translation")).toBe(true);
		expect(i18next.t("basicFormatOption")).toBe(en.basicFormatOption);
	});
});

describe("i18n document language", () => {
	afterAll(async () => {
		await i18next.changeLanguage("en");
	});

	it("puts the initialised language on the document element", () => {
		expect(document.documentElement.lang).toBe(i18next.resolvedLanguage);
		expect(document.documentElement.lang).toBe("en");
	});

	it("follows a language switch", async () => {
		await i18next.changeLanguage("de");

		expect(document.documentElement.lang).toBe("de");
	});
});
