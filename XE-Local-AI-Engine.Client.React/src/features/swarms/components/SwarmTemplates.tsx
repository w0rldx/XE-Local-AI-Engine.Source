import { Alert, Button, Card, Checkbox, Code, Group, Select, Stack, Text, TextInput } from "@mantine/core";
import { useState } from "react";
import { useTranslation } from "react-i18next";

import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { DialogShell } from "@/core/ui/components/DialogShell/DialogShell";
import { FieldWithInfo } from "@/core/ui/components/FieldInfo/FieldInfo";
import { InlineErrorAlert } from "@/core/ui/components/InlineErrorAlert/InlineErrorAlert";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { type Member, type Template, templateProjection } from "@/features/swarms/models/SwarmSetupModel";
import { useSwarmTemplates } from "@/features/swarms/queries/useSwarms";

interface Props {
	members: Member[];
	budget: Member["budget"];
	loaded: Template | null;
	setLoaded: (template: Template | null) => void;
	open: (template: Template) => void;
}
export function SwarmTemplates({ members, budget, loaded, setLoaded, open }: Props) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const [name, setName] = useState(loaded?.setup.name ?? "");
	const [references, setReferences] = useState(loaded?.setup.roles.some((role) => role.definitionId) ?? false);
	const [offset, setOffset] = useState(0);
	const [selected, setSelected] = useState<string | null>(loaded?.id ?? null);
	const [preview, setPreview] = useState<"new" | "update" | null>(null);
	const { list, save, remove } = useSwarmTemplates(offset);
	const items = list.data?.templates ?? [];
	const current = items.find((item) => item.id === selected);
	const setup = templateProjection(name, members, budget, references);
	const busy = save.isPending || remove.isPending;
	const error = save.error ?? remove.error ?? list.error;
	const load = async () => {
		if (
			!current ||
			!(await confirm({
				title: t("pages.swarms.templates.open"),
				description: t("pages.swarms.templates.replace"),
				confirmationText: t("pages.swarms.templates.open"),
				cancellationText: t("pages.swarms.keep"),
			}))
		) {
			return;
		}
		open(current);
		setName(current.setup.name);
		setReferences(current.setup.roles.some((role) => role.definitionId));
	};
	const discard = async () => {
		if (
			!current ||
			!(await confirm({
				title: t("pages.swarms.templates.delete"),
				description: t("pages.swarms.templates.deleteHint", { name: current.setup.name }),
				confirmationText: t("pages.swarms.templates.delete"),
				cancellationText: t("pages.swarms.keep"),
			}))
		) {
			return;
		}
		remove.mutate(
			{ path: { templateId: current.id, version: current.version } },
			{
				onSuccess: () => {
					setSelected(null);
					if (current.id === loaded?.id) {
						setLoaded(null);
					}
				},
			},
		);
	};
	const submit = () => {
		if (!setup || !preview || (preview === "update" && !loaded)) {
			return;
		}
		const body =
			preview === "update" && loaded
				? { id: loaded.id, expectedVersion: loaded.version, setup }
				: { expectedVersion: "0", setup };
		save.mutate(
			{ body },
			{
				onSuccess: (entry) => {
					setLoaded(entry);
					setSelected(entry.id);
					setOffset(0);
					setPreview(null);
				},
			},
		);
	};
	return (
		<Card withBorder={true}>
			<Stack>
				<Text size="sm">{t("pages.swarms.templates.hint")}</Text>
				{error && !preview && <InlineErrorAlert message={apiErrorMessage(error, t("pages.swarms.templates.failed"))} />}
				<Select
					label={t("pages.swarms.templates.saved")}
					value={selected}
					clearable={true}
					disabled={list.isPending || busy}
					data={items.map((item) => ({
						value: item.id,
						label: `${item.setup.name} · v${item.version} · ${item.id.slice(0, 8)}`,
					}))}
					onChange={setSelected}
				/>
				<Group>
					<Button variant="light" onClick={load} disabled={!current || busy}>
						{t("pages.swarms.templates.open")}
					</Button>
					<Button variant="subtle" color="red" onClick={discard} disabled={!current || busy}>
						{t("pages.swarms.templates.delete")}
					</Button>
					{offset > 0 && (
						<Button
							variant="default"
							onClick={() => {
								setOffset(offset - 20);
								setSelected(null);
							}}
						>
							{t("pages.swarms.templates.previous")}
						</Button>
					)}
					{items.length === 20 && (
						<Button
							variant="default"
							onClick={() => {
								setOffset(offset + 20);
								setSelected(null);
							}}
						>
							{t("pages.swarms.templates.next")}
						</Button>
					)}
				</Group>
				<TextInput
					label={t("pages.swarms.templates.name")}
					value={name}
					onChange={(event) => setName(event.currentTarget.value)}
					maxLength={100}
				/>
				<FieldWithInfo label={t("pages.swarms.templates.definitions")} text={t("pages.swarms.templates.definitionsHint")}>
					<Checkbox
						label={t("pages.swarms.templates.definitions")}
						checked={references}
						onChange={(event) => setReferences(event.currentTarget.checked)}
					/>
				</FieldWithInfo>
				<Group>
					<Button variant="light" disabled={!setup || busy} onClick={() => setPreview("new")}>
						{t("pages.swarms.templates.save")}
					</Button>
					{loaded && (
						<Button variant="light" disabled={!setup || busy} onClick={() => setPreview("update")}>
							{t("pages.swarms.templates.update", { name: loaded.setup.name })}
						</Button>
					)}
				</Group>
				{name && !setup && <Alert color="orange">{t("pages.swarms.templates.invalid")}</Alert>}
				<DialogShell
					opened={preview !== null}
					onClose={() => setPreview(null)}
					title={t("pages.swarms.templates.preview")}
					size="lg"
				>
					<Stack>
						<Text>{t("pages.swarms.templates.review")}</Text>
						<Code block={true} style={{ whiteSpace: "pre-wrap", overflowWrap: "anywhere" }}>
							{JSON.stringify(setup, null, 2)}
						</Code>
						{save.isError && <InlineErrorAlert message={apiErrorMessage(save.error, t("pages.swarms.templates.failed"))} />}
						<Group justify="flex-end">
							<Button variant="default" onClick={() => setPreview(null)}>
								{t("pages.swarms.keep")}
							</Button>
							<Button loading={save.isPending} onClick={submit}>
								{t("pages.swarms.templates.confirm")}
							</Button>
						</Group>
					</Stack>
				</DialogShell>
			</Stack>
		</Card>
	);
}
