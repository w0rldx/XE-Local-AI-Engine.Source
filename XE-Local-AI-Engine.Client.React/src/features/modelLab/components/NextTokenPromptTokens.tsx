import { Alert, Group, Loader, Paper, ScrollArea, Stack, Text, Title } from "@mantine/core";
import { memo, useMemo, useState } from "react";
import { useTranslation } from "react-i18next";

import { ApiError } from "@/core/api/errors/ApiError";
import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import type {
	XeLocalAiEngineClientEndpointsModelLabV1ModelLabPromptTokenResponse as PromptTokenResponse,
	XeLocalAiEngineClientEndpointsModelLabV1ModelLabPromptTokensResponse as PromptTokens,
} from "@/core/api/generated/types.gen";
import { logprobTextLabel } from "@/core/directInference/DirectInferenceModels";
import { VLLM_RUNTIME_ID } from "@/core/models/LocalModelProviders";
import classes from "@/features/modelLab/components/NextTokenPromptTokens.module.css";
import { MeasuredByBadge } from "@/features/modelLab/components/NextTokenStepView";
import { moveFocusAmongButtons, useRovingTabStop } from "@/features/modelLab/models/ModelLabFocus";

// `raw` is the runtime's vocabulary entry when the piece shown was read back from it.
type PromptToken = PromptTokenResponse & { raw?: string };

const visibleWhitespace: Record<string, string> = { " ": "·", "\n": "↵", "\t": "⇥", "\r": "␍" };

// A space or a newline token would otherwise be a blank chip.
function visiblePiece(piece: string): string {
	return piece === "" ? "∅" : piece.replace(/[ \n\t\r]/g, (character) => visibleWhitespace[character] ?? character);
}

// Byte-level BPE vocabularies (GPT-2 style) spell each byte as one character, shifting the unprintable ones past U+00FF
// (a space is Ġ, a newline Ċ). The inverse table reads an entry back to its bytes.
const byteOfCharacter = (() => {
	const printable = (byte: number): boolean =>
		(byte >= 0x21 && byte <= 0x7e) || (byte >= 0xa1 && byte <= 0xac) || (byte >= 0xae && byte <= 0xff);
	const table = new Map<string, number>();
	let shifted = 0;
	for (let byte = 0; byte < 256; byte++) {
		table.set(String.fromCodePoint(printable(byte) ? byte : 256 + shifted++), byte);
	}
	return table;
})();
const strictUtf8 = new TextDecoder("utf-8", { fatal: true });

// A byte-level vocabulary spells a space Ġ and a newline Ċ, so any prompt it tokenized carries one of them; a
// SentencePiece or WordPiece vocabulary has neither, and its letters past U+00FF (ć, č) are text, not bytes.
const byteLevelMarker = /[\u0120\u010A]/;

/** Whether a prompt's vocabulary entries are byte-level BPE, judged over the whole prompt. */
function isByteLevelVocabulary(pieces: readonly (string | null | undefined)[]): boolean {
	return pieces.some((piece) => piece != null && byteLevelMarker.test(piece));
}

/**
 * A vocabulary entry as text: a byte-level entry read back to its bytes, SentencePiece's ▁ as a space. An entry that is
 * no whole text, or that decodes to a control character, stays raw.
 */
function readableVocabularyPiece(raw: string, byteLevel: boolean): string {
	const bytes = byteLevel ? Array.from(raw, (character) => byteOfCharacter.get(character)) : [];
	if (byteLevel && bytes.every((byte) => byte !== undefined)) {
		try {
			const text = strictUtf8.decode(Uint8Array.from(bytes));
			// biome-ignore lint/suspicious/noControlCharactersInRegex: the C0 controls are what this rejects.
			return /[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]/.test(text) ? raw : text;
		} catch {
			// Part of a multi-byte character: no text on its own.
			return raw;
		}
	}
	return raw.replaceAll("▁", " ");
}

// A runtime that returns no text for a token (the piece is null) is shown by its id.
function chipText(token: PromptToken): string {
	return token.piece == null ? `#${token.id}` : visiblePiece(token.piece);
}

function pieceLabel(token: PromptToken): string {
	return token.piece == null ? `#${token.id}` : logprobTextLabel(token.piece);
}

// The server refuses with ModelNotLoaded when the model was unloaded or its server went away: reading never loads it.
function isModelNotLoaded(error: unknown): boolean {
	return (
		error instanceof ApiError &&
		error.statusCode === 409 &&
		(error.apiProblemDetails as unknown as Record<string, unknown> | undefined)?.["reason"] === "ModelNotLoaded"
	);
}

interface TokenChipsProps {
	tokens: readonly PromptToken[];
	label: string;
	onActivate: (index: number) => void;
}

// Memoized: pointing at a chip changes the readout, not the up to several thousand chips.
const TokenChips = memo(function TokenChips({ tokens, label, onActivate }: TokenChipsProps) {
	const { t } = useTranslation();
	// One Tab stop, on the first chip until focus moves; the arrow keys move between the others.
	const stop = useRovingTabStop(-1, tokens.length);
	return (
		<Group gap={2} role="group" aria-label={label} onKeyDown={moveFocusAmongButtons}>
			{tokens.map((token, index) => {
				const values = { piece: pieceLabel(token), id: token.id };
				return (
					<button
						// biome-ignore lint/suspicious/noArrayIndexKey: tokens repeat, and a run's list never reorders.
						key={index}
						type="button"
						tabIndex={stop.tabIndexFor(index)}
						className={classes["chip"]}
						data-special={token.special}
						title={token.raw}
						aria-label={
							token.special
								? t("pages.modelLab.nextToken.ui.promptTokens.chipSpecial", "{{piece}}, id {{id}}, control token", values)
								: t("pages.modelLab.nextToken.ui.promptTokens.chip", "{{piece}}, id {{id}}", values)
						}
						onFocus={() => {
							stop.onFocusAt(index);
							onActivate(index);
						}}
						onMouseEnter={() => onActivate(index)}
						onClick={() => onActivate(index)}
						data-testid="model-lab-prompt-token"
					>
						{chipText(token)}
					</button>
				);
			})}
		</Group>
	);
});

interface NextTokenPromptTokensProps {
	pending: boolean;
	data: PromptTokens | undefined;
	error: unknown;
	// The runtime that reads the tokens, named while they load.
	runtimeName: string;
}

// The run's prompt as the model read it: the chat template applied, then tokenized by the loaded model's server.
export function NextTokenPromptTokens({ pending, data, error, runtimeName }: NextTokenPromptTokensProps) {
	const { t } = useTranslation();
	const [active, setActive] = useState<number | null>(null);
	// vLLM lists vocabulary entries (`Ġhi`), not text; llama.cpp already detokenized its pieces.
	const vocabulary = data?.measuredBy === VLLM_RUNTIME_ID;
	const tokens = useMemo<readonly PromptToken[]>(() => {
		const listed = data?.tokens ?? [];
		if (!vocabulary) {
			return listed;
		}
		const byteLevel = isByteLevelVocabulary(listed.map((token) => token.piece));
		return listed.map((token) =>
			token.piece == null ? token : { ...token, piece: readableVocabularyPiece(token.piece, byteLevel), raw: token.piece },
		);
	}, [data, vocabulary]);
	const activeToken = active === null ? undefined : tokens[active];
	const readout = activeToken && {
		position: (active ?? 0) + 1,
		total: tokens.length,
		piece: pieceLabel(activeToken),
		id: activeToken.id,
	};
	const title = t("pages.modelLab.nextToken.ui.promptTokens.title", "Prompt tokens");
	return (
		<Paper withBorder={true} p="md" data-testid="model-lab-prompt-tokens">
			<Stack gap="sm">
				<Group gap="xs" justify="space-between">
					<Title order={5}>{title}</Title>
					{/* Measured only once the tokens arrived: no claim while they load or after the read failed. */}
					{data && <MeasuredByBadge runtimeId={data.measuredBy} />}
				</Group>
				{/* The server checks each distinct token on its own, so a long prompt takes a moment. */}
				{pending && (
					<Group gap="xs" data-testid="model-lab-prompt-tokens-loading">
						<Loader size="sm" />
						<Text size="sm" c="dimmed">
							{t(
								"pages.modelLab.nextToken.ui.promptTokens.loading",
								"Reading the prompt's tokens from {{runtime}}. A long prompt can take a moment.",
								{ runtime: runtimeName },
							)}
						</Text>
					</Group>
				)}
				{error !== null &&
					(isModelNotLoaded(error) ? (
						<Text size="sm" c="dimmed" data-testid="model-lab-prompt-tokens-not-loaded">
							{t(
								"pages.modelLab.nextToken.ui.promptTokens.notLoaded",
								"The model was unloaded, or its server stopped, before its prompt tokens could be read. Run again to see them.",
							)}
						</Text>
					) : (
						<Alert color="red" data-testid="model-lab-prompt-tokens-failed">
							{apiErrorMessage(
								error,
								t("pages.modelLab.nextToken.ui.promptTokens.failed", "The prompt tokens could not be read."),
							)}
						</Alert>
					))}
				{data && (
					<>
						<Text size="sm" data-testid="model-lab-prompt-tokens-count">
							{t(
								"pages.modelLab.nextToken.ui.promptTokens.count",
								"The model read {{tokens}} tokens: your prompt with the chat template applied.",
								{ tokens: data.tokenCount },
							)}
						</Text>
						{data.truncated && (
							<Text size="sm" c="dimmed" data-testid="model-lab-prompt-tokens-truncated">
								{t("pages.modelLab.nextToken.ui.promptTokens.truncated", "Only the first {{shown}} tokens are shown.", {
									shown: data.tokens.length,
								})}
							</Text>
						)}
						<Text size="xs" c="dimmed">
							{vocabulary
								? t(
										"pages.modelLab.nextToken.ui.promptTokens.legendVocabulary",
										"Tokens are the tokenizer's vocabulary entries with their space and newline markers read back; point at one for the raw entry. · marks a space, ↵ a newline, ⇥ a tab.",
									)
								: t(
										"pages.modelLab.nextToken.ui.promptTokens.legend",
										"Tokens llama.cpp parses as control tokens have a dashed outline. · marks a space, ↵ a newline, ⇥ a tab.",
									)}
						</Text>
						<ScrollArea.Autosize mah={240}>
							<TokenChips tokens={tokens} label={title} onActivate={setActive} />
						</ScrollArea.Autosize>
						<Text size="sm" ff="monospace" aria-live="polite" data-testid="model-lab-prompt-tokens-readout">
							{readout
								? activeToken?.special
									? t(
											"pages.modelLab.nextToken.ui.promptTokens.readoutSpecial",
											"Token {{position}} of {{total}}: {{piece}}, id {{id}}, control token",
											readout,
										)
									: t(
											"pages.modelLab.nextToken.ui.promptTokens.readout",
											"Token {{position}} of {{total}}: {{piece}}, id {{id}}",
											readout,
										)
								: t(
										"pages.modelLab.nextToken.ui.promptTokens.pick",
										"Point at a token, or move to it with the arrow keys, to see its id.",
									)}
						</Text>
						{activeToken?.raw !== undefined && activeToken.raw !== activeToken.piece && (
							<Text size="sm" ff="monospace" c="dimmed" data-testid="model-lab-prompt-tokens-raw">
								{t("pages.modelLab.nextToken.ui.promptTokens.raw", "Vocabulary entry: {{raw}}", { raw: activeToken.raw })}
							</Text>
						)}
					</>
				)}
			</Stack>
		</Paper>
	);
}
