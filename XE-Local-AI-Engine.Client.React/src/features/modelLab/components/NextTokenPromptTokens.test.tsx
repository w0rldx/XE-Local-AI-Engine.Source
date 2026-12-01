// @vitest-environment jsdom

// The prompt-token panel for a runtime that returns no rendered prompt or control marks and lists vocabulary entries
// instead of text (vLLM): a token without text shows its id, a token without a mark is a plain chip, an entry's
// byte-level markers read back as text with the raw entry kept in the title, and the basis badge names the runtime.

import { fireEvent, screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";

import type { XeLocalAiEngineClientEndpointsModelLabV1ModelLabPromptTokensResponse as PromptTokens } from "@/core/api/generated/types.gen";
import { NextTokenPromptTokens } from "@/features/modelLab/components/NextTokenPromptTokens";
import { jsonRoute } from "@/test/msw/Handlers";
import { server } from "@/test/msw/Server";
import { renderWithProviders } from "@/test/RenderWithProviders";
import { setupMswServer } from "@/test/UseMswServer";

setupMswServer();

// As the wire carries it: JSON nulls for what the runtime does not return, vocabulary entries as the tokenizer spells them.
function vllmTokens(pieces: readonly (string | null)[]): PromptTokens {
	return JSON.parse(
		JSON.stringify({
			renderedPrompt: null,
			tokens: pieces.map((piece, index) => ({ id: 9700 + index, piece, special: null })),
			tokenCount: pieces.length,
			truncated: false,
			measuredBy: "vllm",
		}),
	) as PromptTokens;
}

function chips(): HTMLElement[] {
	return within(screen.getByTestId("model-lab-prompt-tokens")).getAllByTestId("model-lab-prompt-token");
}

describe("NextTokenPromptTokens", () => {
	it("shows a token without text by its id, and a token without a mark as a plain chip", () => {
		server.use(jsonRoute("get", "runtimes", { runtimes: [] }));
		renderWithProviders(
			<NextTokenPromptTokens pending={false} data={vllmTokens([null, "user"])} error={null} runtimeName="vLLM" />,
		);

		expect(chips().map((chip) => chip.textContent)).toEqual(["#9700", "user"]);
		expect(chips().map((chip) => chip.dataset["special"])).toEqual([undefined, undefined]);
		expect(chips()[0]?.getAttribute("aria-label")).toBe("#9700, id 9700");
		expect(chips()[1]?.getAttribute("aria-label")).toBe('"user", id 9701');
	});

	it("reads vLLM's byte-level space and newline markers back as text and keeps the raw entry in the title", () => {
		server.use(jsonRoute("get", "runtimes", { runtimes: [] }));
		// Ġhi is " hi", Ċ a newline, ÃŃ the two UTF-8 bytes of "í", ▁the SentencePiece's " the", Ã alone half a character.
		renderWithProviders(
			<NextTokenPromptTokens
				pending={false}
				data={vllmTokens(["Ġhi", "Ċ", "ÃŃ", "▁the", "Ã"])}
				error={null}
				runtimeName="vLLM"
			/>,
		);

		expect(chips().map((chip) => chip.textContent)).toEqual(["·hi", "↵", "í", "·the", "Ã"]);
		expect(chips().map((chip) => chip.getAttribute("title"))).toEqual(["Ġhi", "Ċ", "ÃŃ", "▁the", "Ã"]);
		fireEvent.mouseEnter(chips()[0] as HTMLElement);
		expect(screen.getByTestId("model-lab-prompt-tokens-readout").textContent).toBe('Token 1 of 5: " hi", id 9700');
		// The raw entry is in the readout too, which follows focus, not only in the hover title.
		expect(screen.getByTestId("model-lab-prompt-tokens-raw").textContent).toBe("Vocabulary entry: Ġhi");
	});

	it("keeps a SentencePiece vocabulary's letters past U+00FF as text instead of reading them as bytes", () => {
		server.use(jsonRoute("get", "runtimes", { runtimes: [] }));
		// No Ġ or Ċ anywhere: not byte-level, so ć and č are Polish and Czech letters, not BEL and CR.
		renderWithProviders(
			<NextTokenPromptTokens
				pending={false}
				data={vllmTokens(["▁Cze", "ść", "▁", "čas", "ć"])}
				error={null}
				runtimeName="vLLM"
			/>,
		);

		expect(chips().map((chip) => chip.textContent)).toEqual(["·Cze", "ść", "·", "čas", "ć"]);
	});

	it("keeps a byte-level entry raw when it reads back to a control character", () => {
		server.use(jsonRoute("get", "runtimes", { runtimes: [] }));
		// ć is byte 0x07 in the byte-level table: a BEL is no text to show.
		renderWithProviders(
			<NextTokenPromptTokens pending={false} data={vllmTokens(["Ġhi", "ć"])} error={null} runtimeName="vLLM" />,
		);

		expect(chips().map((chip) => chip.textContent)).toEqual(["·hi", "ć"]);
	});

	it("names the runtime that reads the tokens while they load", () => {
		renderWithProviders(<NextTokenPromptTokens pending={true} data={undefined} error={null} runtimeName="vLLM" />);

		expect(screen.getByTestId("model-lab-prompt-tokens-loading").textContent).toBe(
			"Reading the prompt's tokens from vLLM. A long prompt can take a moment.",
		);
	});

	it("names the runtime that measured the tokens by the name the node lists it under", async () => {
		server.use(
			jsonRoute("get", "runtimes", {
				runtimes: [
					{
						runtimeId: "vllm",
						displayName: "vLLM",
						formats: ["Safetensors"],
						residency: "FixedFootprintTenant",
						requiresTurnLease: true,
						verification: "RequiredBeforeOffer",
						canManage: true,
					},
				],
			}),
		);
		renderWithProviders(<NextTokenPromptTokens pending={false} data={vllmTokens(["hi"])} error={null} runtimeName="vLLM" />);

		expect(await screen.findByText("Measured by vLLM")).toBeTruthy();
	});

	it("keeps a llama.cpp piece as the text the server detokenized, with no title and no runtime lookup", () => {
		const llama = { ...vllmTokens(["Ġhi"]), measuredBy: "llamacpp", renderedPrompt: "Ġhi" };
		renderWithProviders(<NextTokenPromptTokens pending={false} data={llama} error={null} runtimeName="llama.cpp" />);

		expect(chips()[0]?.textContent).toBe("Ġhi");
		expect(chips()[0]?.getAttribute("title")).toBeNull();
		expect(screen.getByTestId("model-lab-explain-basis").textContent).toBe("Measured by llama.cpp");
	});
});
