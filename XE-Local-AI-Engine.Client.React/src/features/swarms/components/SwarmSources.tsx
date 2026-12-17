import {
	Alert,
	Button,
	Card,
	FileInput,
	Group,
	MultiSelect,
	Select,
	SimpleGrid,
	Stack,
	Text,
	Textarea,
	TextInput,
	Title,
} from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";
import { z } from "zod";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { getErrorStatus } from "@/core/api/errors/RetryClassification";
import { formatBytes } from "@/core/formatting/BytesFormatting";
import { FieldWithInfo } from "@/core/ui/components/FieldInfo/FieldInfo";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { audienceOptions, labelOf, type SendCommand, type SwarmState } from "@/features/swarms/models/SwarmModels";
import { useSwarmCollections, useSwarmPart, type useUploadSwarmSource } from "@/features/swarms/queries/useSwarms";

interface Props {
	stale: boolean;
	upload: ReturnType<typeof useUploadSwarmSource>;
	state: SwarmState;
	version: number;
	workspaceId: string;
	send: SendCommand;
	disabled: boolean;
	busy: boolean;
}
type Source = NonNullable<NonNullable<SwarmState["session"]>["sources"]>[number];
const sourceName = z
	.string()
	.trim()
	.min(1)
	.max(120)
	.regex(/^[^/\\:]+$/);
const validRange = z
	.object({ start: z.string().regex(/^\d+$/).transform(Number), end: z.string().regex(/^\d+$/).transform(Number) })
	.refine(({ start, end }) => end > start);

export function SwarmSources(props: Props) {
	const { t } = useTranslation();
	const sources = props.state.session?.sources ?? [];
	const [selected, setSelected] = useState<string | null>(null);
	const current = sources.find((item) => item.id === selected) ?? sources.at(-1);
	return (
		<Stack>
			<Alert>{t("pages.swarms.documents.intro")}</Alert>
			<AddSource {...props} added={() => setSelected(null)} />
			{current && !props.stale && (
				<Select
					label={t("pages.swarms.documents.inspect")}
					value={current.id}
					data={sources.map((item) => ({ value: item.id, label: `${item.name} · ${item.id.slice(0, 8)}` }))}
					onChange={setSelected}
					allowDeselect={false}
				/>
			)}
			{current && <SourceDetails key={current.generation} {...props} source={current} />}
		</Stack>
	);
}

function AddSource({
	state,
	version,
	workspaceId,
	disabled,
	send,
	added,
	stale,
	upload: selection,
}: Props & { added: () => void }) {
	const { t } = useTranslation();
	const { file, setFile, mutation: upload } = selection;
	const [kind, setKind] = useState(file ? "Upload" : "Paste");
	const [name, setName] = useState("");
	const [text, setText] = useState("");
	const [revisionId, setRevisionId] = useState<string | null>(null);
	const [collection, setCollection] = useState<string | null>(null);
	const [offset, setOffset] = useState(0);
	const [documentId, setDocumentId] = useState<string | null>(null);
	const search = kind === "Knowledge";
	const writing = kind === "Paste" || search;
	const { collections, documents } = useSwarmCollections(search, collection, offset);
	const files = stale ? [] : (state.files ?? []).filter((item) => !item.revision.deleted);
	const invalid =
		(writing && (!sourceName.safeParse(name).success || !text.trim() || (search && !collection))) ||
		(kind === "WorkSession" && !revisionId) ||
		(kind === "Upload" && !file);
	const submit = () => {
		if (invalid || disabled) {
			return;
		}
		const onSuccess = () => {
			setName("");
			setText("");
			setFile(null);
			setRevisionId(null);
			upload.reset();
			added();
		};
		if (kind === "Upload" && file) {
			// A conflict rejected this version. A lost response still needs the original receipt.
			const retry = upload.isError && getErrorStatus(upload.error) !== 409 && upload.variables.body.file === file;
			const request = retry
				? upload.variables
				: { path: { workspaceId, operationId: crypto.randomUUID(), expectedVersion: version }, body: { file } };
			upload.mutate(request, { onSuccess });
			return;
		}
		if (kind === "WorkSession") {
			send({ action: "AddSource", source: { kind, revisionId } }, onSuccess);
			return;
		}
		send(
			{
				action: "AddSource",
				source: { kind, name: name.trim(), text, ...(search ? { collectionId: collection, documentId } : {}) },
			},
			onSuccess,
		);
	};
	return (
		<Card withBorder={true}>
			<Stack>
				<Title order={3} size="h4">
					{t("pages.swarms.documents.add")}
				</Title>
				<Select
					label={t("pages.swarms.documents.kind")}
					disabled={upload.isPending}
					data={["Paste", "Upload", "WorkSession", "Knowledge"].map((value) => ({
						value,
						label: t(`pages.swarms.documents.kindName.${value}`),
					}))}
					value={kind}
					allowDeselect={false}
					onChange={(value) => {
						if (value) {
							upload.reset();
							setKind(value);
							setText("");
							setFile(null);
							setRevisionId(null);
						}
					}}
				/>
				{writing && (
					<TextInput
						label={t("pages.swarms.documents.name")}
						maxLength={120}
						value={name}
						onChange={(event) => setName(event.currentTarget.value)}
					/>
				)}
				{search && (
					<>
						<Text size="sm">{t("pages.swarms.documents.searchHint")}</Text>
						{(collections.isError || documents.isError) && (
							<InlineErrorAlert message={apiErrorMessage(collections.error ?? documents.error, t("pages.swarms.loadFailed"))} />
						)}
						<Select
							label={t("pages.swarms.documents.collection")}
							data={collections.data?.items.map((item) => item.collectionId) ?? []}
							searchable={true}
							value={collection}
							onChange={(id) => {
								setCollection(id);
								setOffset(0);
								setDocumentId(null);
							}}
						/>
						{collection && (
							<>
								<Select
									label={t("pages.swarms.documents.document")}
									placeholder={t("pages.swarms.documents.collectionOnly")}
									value={documentId}
									onChange={setDocumentId}
									data={
										documents.data?.items
											.filter((item) => item.status === "Indexed")
											.map((item) => ({ value: item.documentId, label: item.displayName })) ?? []
									}
									searchable={true}
									clearable={true}
								/>
								{(documents.data?.totalCount ?? 0) > 25 && (
									<Group>
										<Button
											variant="default"
											disabled={offset === 0}
											onClick={() => {
												setOffset(offset - 25);
												setDocumentId(null);
											}}
										>
											{t("pages.swarms.documents.prev")}
										</Button>
										<Button
											variant="default"
											disabled={offset + 25 >= (documents.data?.totalCount ?? 0)}
											onClick={() => {
												setOffset(offset + 25);
												setDocumentId(null);
											}}
										>
											{t("pages.swarms.documents.next")}
										</Button>
									</Group>
								)}
							</>
						)}
					</>
				)}
				{writing && (
					<Textarea
						label={t(search ? "pages.swarms.documents.search" : "pages.swarms.documents.text")}
						minRows={search ? 2 : 6}
						maxLength={search ? 512 : 80000}
						value={text}
						onChange={(event) => setText(event.currentTarget.value)}
					/>
				)}
				{kind === "Upload" && (
					<FileInput
						label={t("pages.swarms.documents.file")}
						description={t("pages.swarms.documents.fileHint")}
						clearable={true}
						value={file}
						disabled={upload.isPending}
						onChange={(value) => {
							upload.reset();
							setFile(value);
						}}
					/>
				)}
				{kind === "WorkSession" && (
					<Select
						label={t("pages.swarms.documents.copy")}
						description={t("pages.swarms.documents.copyHint")}
						data={files.map((item) => ({ value: item.revision.id, label: item.name }))}
						value={revisionId}
						onChange={setRevisionId}
					/>
				)}
				{upload.isError && <InlineErrorAlert message={apiErrorMessage(upload.error, t("pages.swarms.commandFailed"))} />}
				<Group>
					<Button disabled={disabled || invalid || upload.isPending} loading={upload.isPending} onClick={submit}>
						{t("pages.swarms.documents.store")}
					</Button>
				</Group>
			</Stack>
		</Card>
	);
}

function SourceDetails({ state, version, workspaceId, disabled, busy, stale, send, source }: Props & { source: Source }) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const [selected, setAudience] = useState(source.audience ?? []);
	const { entries, eligible } = audienceOptions(state);
	const audience = eligible(selected);
	const [mode, setMode] = useState(source.mode ?? "Full");
	const [start, setStart] = useState(String(source.start ?? 0));
	const [end, setEnd] = useState(String(source.end ?? source.length));
	const [index, setIndex] = useState(1);
	const part = useSwarmPart(workspaceId, source.id, index, version, !stale && !source.stale);
	if (stale) {
		return null;
	}
	const range = validRange.safeParse({ start, end });
	const invalid = mode === "Excerpt" && (!range.success || range.data.end > source.length);
	const ids = eligible(source.audience ?? []);
	const unchanged =
		mode === source.mode &&
		(mode !== "Excerpt" || (range.data?.start === source.start && range.data?.end === source.end)) &&
		ids.length === audience.length &&
		ids.every((id) => audience.includes(id));
	const save = async () => {
		if (
			invalid ||
			unchanged ||
			!(await confirm({
				title: t("pages.swarms.documents.confirm"),
				description: t("pages.swarms.documents.confirmHint", {
					source: source.name,
					audience: audience.map((id) => labelOf(state, id)).join(", ") || t("pages.swarms.documents.private"),
				}),
				confirmationText: t("pages.swarms.documents.apply"),
				cancellationText: t("pages.swarms.keep"),
			}))
		) {
			return;
		}
		send({
			action: "ShareSource",
			source: { kind: "Access", sourceId: source.id, mode, audience, ...(mode === "Excerpt" ? range.data : {}) },
		});
	};
	const remove = async () => {
		if (
			await confirm({
				title: t("pages.swarms.documents.remove"),
				description: t("pages.swarms.documents.removeHint"),
				confirmationText: t("pages.swarms.documents.remove"),
				cancellationText: t("pages.swarms.keep"),
			})
		) {
			send({ action: "RemoveSource", source: { kind: "Access", sourceId: source.id } });
		}
	};
	return (
		<Card withBorder={true}>
			<Stack>
				<Title order={3} size="h4">
					{source.name}
				</Title>
				<Text>
					{t(`pages.swarms.documents.kindName.${source.origin}`)} · {formatBytes(source.bytes)} ·{" "}
					{t("pages.swarms.documents.length", { count: source.length })}
				</Text>
				<Text size="xs" c="dimmed">
					SHA-256 · {source.digest}
				</Text>
				{source.pins?.map((pin) => (
					<Text key={pin.chunkId} size="xs">
						{pin.collectionId} · {pin.documentId} · {pin.chunkId}
					</Text>
				))}
				{source.partial && <Alert color="orange">{t("pages.swarms.documents.partial")}</Alert>}
				<Text>
					{t("pages.swarms.documents.exposure", {
						names: ids.map((id) => labelOf(state, id)).join(", ") || t("pages.swarms.documents.private"),
					})}
				</Text>
				{source.stale ? (
					<Alert color="orange">{t("pages.swarms.documents.stale")}</Alert>
				) : (
					<>
						{part.isError && <InlineErrorAlert message={apiErrorMessage(part.error, t("pages.swarms.loadFailed"))} />}
						{!part.isError && part.data && (
							<>
								<Text size="xs">
									{t("pages.swarms.documents.range", { start: part.data.start, end: part.data.start + part.data.text.length })}
								</Text>
								<Text mah={260} style={{ overflow: "auto", whiteSpace: "pre-wrap" }}>
									{part.data.text}
								</Text>
							</>
						)}
						{source.parts > 1 && (
							<Group>
								<Button variant="default" disabled={index <= 1} onClick={() => setIndex(index - 1)}>
									{t("pages.swarms.documents.prev")}
								</Button>
								<Text>
									{index} / {source.parts}
								</Text>
								<Button variant="default" disabled={index >= source.parts} onClick={() => setIndex(index + 1)}>
									{t("pages.swarms.documents.next")}
								</Button>
							</Group>
						)}
						<MultiSelect
							label={t("pages.swarms.documents.audience")}
							disabled={disabled}
							data={entries}
							value={audience}
							onChange={setAudience}
						/>
						{source.origin !== "Knowledge" && (
							<FieldWithInfo label={t("pages.swarms.documents.mode")} text={t("pages.swarms.documents.modeHint")}>
								<Select
									label={t("pages.swarms.documents.mode")}
									data={["Full", "Coverage", "Excerpt"].map((value) => ({
										value,
										label: t(`pages.swarms.documents.modeName.${value}`),
									}))}
									allowDeselect={false}
									value={mode}
									disabled={disabled}
									onChange={(value) => value && setMode(value)}
								/>
							</FieldWithInfo>
						)}
						{mode === "Excerpt" && (
							<SimpleGrid cols={2}>
								<TextInput
									label={t("pages.swarms.documents.start")}
									disabled={disabled}
									value={start}
									onChange={(e) => setStart(e.currentTarget.value)}
									inputMode="numeric"
								/>
								<TextInput
									label={t("pages.swarms.documents.end")}
									disabled={disabled}
									value={end}
									onChange={(e) => setEnd(e.currentTarget.value)}
									inputMode="numeric"
								/>
							</SimpleGrid>
						)}
						<Button disabled={disabled || invalid || unchanged || part.isError || !part.data} onClick={save}>
							{t("pages.swarms.documents.apply")}
						</Button>
					</>
				)}
				<Group>
					<Button variant="subtle" color="red" disabled={busy} onClick={remove}>
						{t("pages.swarms.documents.remove")}
					</Button>
				</Group>
			</Stack>
		</Card>
	);
}
