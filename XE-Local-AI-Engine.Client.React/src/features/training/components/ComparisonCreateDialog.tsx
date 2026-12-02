import { Alert, Button, Group, Select, Stack, Text, TextInput } from "@mantine/core";
import { IconAlertTriangle } from "@tabler/icons-react";
import { useEffect, useMemo, useState } from "react";
import { useTranslation } from "react-i18next";

import { ApiError } from "@/core/api/errors/ApiError";
import { apiErrorMessage } from "@/core/api/errors/ApiErrorMessage";
import { DialogShell } from "@/core/ui/components/DialogShell/DialogShell";
import { DisabledReasonTooltip } from "@/core/ui/components/DisabledReasonTooltip/DisabledReasonTooltip";
import { useConfirm } from "@/core/ui/hooks/useConfirm";
import { toast } from "@/core/ui/notifications/Toast";
import { useBenchmarkProjects, useBenchmarkRuns } from "@/features/benchmarks/queries/useBenchmarks";
import { useTrainingRunHub } from "@/features/training/hooks/useTrainingRunHub";
import { type EvaluationRun, isEvaluationActive, isEvaluationUsable } from "@/features/training/models/ComparisonModels";
import {
	useCancelEvaluation,
	useComparisonSuggestion,
	useCreateComparison,
	useCreateEvaluation,
	useDeleteEvaluation,
	useRefreshEvaluations,
	useResumeEvaluation,
	useTrainingEvaluations,
} from "@/features/training/queries/useTrainingComparisons";
import { useTrainingRuns } from "@/features/training/queries/useTrainingRuns";

interface ComparisonCreateDialogProps {
	opened: boolean;
	onClose: () => void;
	/** Preselects and locks the originating run when validation starts from a staged artifact. */
	initialRunId?: string;
	/** Binds the tuned evaluation to these exact staged bytes; its file name is the tuned side's model name. */
	artifact?: { id: string; fileName: string };
	/** Requires two newly-created evaluation ids, ignoring any evaluations already bound to an older report. */
	freshEvaluations?: boolean;
	onComparisonCreated?: (comparisonId: string) => void;
}

/**
 * Pick a training run, let its lineage fill in both sides, create whatever evaluation is still missing, then bind the
 * two into a report. The evaluations are the slow part — they load the model and replay every frozen hold-out sample —
 * so this dialog shows their live progress rather than blocking on them.
 */
export function ComparisonCreateDialog({
	opened,
	onClose,
	initialRunId,
	artifact,
	freshEvaluations = false,
	onComparisonCreated,
}: ComparisonCreateDialogProps) {
	const { t } = useTranslation();
	const [runId, setRunId] = useState<string | null>(initialRunId ?? null);
	const [name, setName] = useState("");
	const [baseBenchmarkRunId, setBaseBenchmarkRunId] = useState<string | null>(null);
	const [tunedBenchmarkRunId, setTunedBenchmarkRunId] = useState<string | null>(null);
	const [benchmarkProjectId, setBenchmarkProjectId] = useState<string | null>(null);
	const [freshEvaluationIds, setFreshEvaluationIds] = useState<Partial<Record<"Base" | "Tuned", string>>>({});

	const runsQuery = useTrainingRuns();
	const suggestionQuery = useComparisonSuggestion(runId);
	const suggestion = suggestionQuery.data ?? null;
	const refreshEvaluations = useRefreshEvaluations();

	const evaluationsQuery = useTrainingEvaluations(runId);
	const evaluations = useMemo(() => evaluationsQuery.data ?? [], [evaluationsQuery.data]);
	const active = evaluations.find((evaluation) => isEvaluationActive(evaluation.status)) ?? null;
	const pollingQuery = useTrainingEvaluations(runId, active != null);
	const rows = pollingQuery.data ?? evaluations;

	// Evaluation events ride the run's own hub group, so subscribing to the run is what makes them live.
	useTrainingRunHub(active != null ? runId : null, refreshEvaluations);

	const projectsQuery = useBenchmarkProjects();
	const benchmarkRunsQuery = useBenchmarkRuns(benchmarkProjectId);

	const createEvaluation = useCreateEvaluation();
	const resumeEvaluation = useResumeEvaluation();
	const createComparison = useCreateComparison();

	// The server refuses an evaluation already bound to a report (`EvaluationBound`), so a side with only bound ones
	// shows Evaluate, which starts a fresh one. A fresh selection another report bound meanwhile is dropped the same way.
	const unbound = rows.filter((evaluation) => evaluation.comparisonId == null);
	// The server evaluates a tuned side only by its staged artifact id; the list page has no artifact, so the run's
	// suggested one stands in, and the side is labelled with the artifact it actually evaluates.
	const tunedArtifactId = artifact?.id ?? suggestion?.tunedArtifactId ?? null;
	const tunedModelName = artifact != null ? artifact.fileName : (suggestion?.tunedModelName ?? null);
	const baseModelName = suggestion?.baseModelName ?? null;
	// By target kind as well as name: a staged artifact may share the installed base model's file name.
	const baseEvaluation = freshEvaluations
		? (unbound.find((evaluation) => evaluation.id === freshEvaluationIds.Base) ?? null)
		: baseModelName == null
			? null
			: (unbound.find((evaluation) => evaluation.targetKind === "InstalledModel" && evaluation.modelName === baseModelName) ??
				null);
	const tunedEvaluation = freshEvaluations
		? (unbound.find((evaluation) => evaluation.id === freshEvaluationIds.Tuned) ?? null)
		: tunedArtifactId == null
			? null
			: (unbound.find(
					(evaluation) => evaluation.targetKind === "StagedTrainingArtifact" && evaluation.sourceArtifactId === tunedArtifactId,
				) ?? null);
	const canCreate = isEvaluationUsable(baseEvaluation) && isEvaluationUsable(tunedEvaluation) && name.trim().length > 0;

	useEffect(() => {
		if (opened && initialRunId != null) {
			setRunId(initialRunId);
		}
		if (opened && freshEvaluations) {
			setFreshEvaluationIds({});
		}
	}, [opened, initialRunId, freshEvaluations]);

	useEffect(() => {
		// The suggested name is a starting point, not a lock: replacing it only while the operator has not typed keeps
		// a hand-written name from being overwritten when the suggestion refetches.
		if (suggestion != null && name.trim().length === 0) {
			setName(`${suggestion.baseModelName ?? "base"} → ${tunedModelName ?? "tuned"}`);
		}
	}, [suggestion, tunedModelName, name]);

	const close = (): void => {
		setRunId(initialRunId ?? null);
		setName("");
		setBenchmarkProjectId(null);
		setBaseBenchmarkRunId(null);
		setTunedBenchmarkRunId(null);
		setFreshEvaluationIds({});
		onClose();
	};

	const startEvaluation = (target: "Base" | "Tuned"): void => {
		if (runId == null) {
			return;
		}
		createEvaluation.mutate(
			{ body: { trainingRunId: runId, target, artifactId: target === "Tuned" ? (tunedArtifactId ?? undefined) : undefined } },
			{
				onSuccess: (response) => {
					if (freshEvaluations) {
						setFreshEvaluationIds((current) => ({ ...current, [target]: response.id }));
					}
				},
				onError: (error) =>
					toast.error(apiErrorMessage(error, t("training.comparisons.create.evaluateFailed", "Could not start the evaluation."))),
			},
		);
	};

	const submit = (): void => {
		if (baseEvaluation == null || tunedEvaluation == null) {
			return;
		}
		createComparison.mutate(
			{
				body: {
					name: name.trim(),
					baseEvaluationRunId: baseEvaluation.id,
					tunedEvaluationRunId: tunedEvaluation.id,
					baseBenchmarkRunId: baseBenchmarkRunId ?? undefined,
					tunedBenchmarkRunId: tunedBenchmarkRunId ?? undefined,
					trainingRunId: runId ?? undefined,
				},
			},
			{
				onSuccess: (response) => {
					onComparisonCreated?.(response.id);
					close();
				},
				onError: (error) =>
					toast.error(apiErrorMessage(error, t("training.comparisons.create.failed", "Could not create the comparison report."))),
			},
		);
	};

	const benchmarkRunOptions = (benchmarkRunsQuery.data?.items ?? []).map((run) => ({
		value: run.id,
		label: run.primaryModelName,
	}));

	return (
		<DialogShell onClose={close} opened={opened} size="lg" title={t("training.comparisons.create.title", "New comparison")}>
			<Stack gap="md">
				<Select
					data={(runsQuery.data ?? []).map((run) => ({ value: run.id, label: `${run.status} · ${run.id.slice(0, 8)}` }))}
					disabled={initialRunId != null}
					label={t("training.comparisons.create.run", "Training run")}
					onChange={setRunId}
					placeholder={t("training.comparisons.create.runPlaceholder", "Pick a finished training run")}
					searchable={true}
					value={runId}
				/>

				{suggestion?.unavailableReason == null ? null : (
					<Alert color="yellow" icon={<IconAlertTriangle size={16} />}>
						{suggestion.unavailableReason}
					</Alert>
				)}

				{suggestion == null ? null : (
					<Stack gap="xs">
						<EvaluationSide
							evaluation={baseEvaluation}
							label={t("training.comparisons.create.baseEvaluation", "Base evaluation")}
							modelName={suggestion.baseModelName}
							onEvaluate={() => startEvaluation("Base")}
							onResume={(id) =>
								resumeEvaluation.mutate(
									{ path: { evaluationId: id } },
									{
										onError: (error) =>
											toast.error(
												apiErrorMessage(
													error,
													t("training.comparisons.evaluation.resumeFailed", "Could not resume the evaluation."),
												),
											),
									},
								)
							}
							pending={createEvaluation.isPending}
						/>
						<EvaluationSide
							evaluation={tunedEvaluation}
							label={t("training.comparisons.create.tunedEvaluation", "Tuned evaluation")}
							modelName={tunedModelName}
							onEvaluate={() => startEvaluation("Tuned")}
							onResume={(id) =>
								resumeEvaluation.mutate(
									{ path: { evaluationId: id } },
									{
										onError: (error) =>
											toast.error(
												apiErrorMessage(
													error,
													t("training.comparisons.evaluation.resumeFailed", "Could not resume the evaluation."),
												),
											),
									},
								)
							}
							pending={createEvaluation.isPending}
						/>
					</Stack>
				)}

				<TextInput
					label={t("training.comparisons.create.name", "Report name")}
					onChange={(event) => setName(event.currentTarget.value)}
					value={name}
				/>

				<Stack gap="xs">
					<Text c="dimmed" size="sm">
						{t("training.comparisons.create.benchmarkPairing", "Optional benchmark pairing")}
					</Text>
					<Select
						clearable={true}
						data={(projectsQuery.data ?? []).map((project) => ({ value: project.id, label: project.name }))}
						label={t("training.comparisons.create.benchmarkProject", "Benchmark project")}
						onChange={(value) => {
							setBenchmarkProjectId(value);
							setBaseBenchmarkRunId(null);
							setTunedBenchmarkRunId(null);
						}}
						value={benchmarkProjectId}
					/>
					<Group grow={true}>
						<Select
							clearable={true}
							data={benchmarkRunOptions}
							disabled={benchmarkProjectId == null}
							label={t("training.comparisons.create.baseBenchmark", "Base benchmark run")}
							onChange={setBaseBenchmarkRunId}
							value={baseBenchmarkRunId}
						/>
						<Select
							clearable={true}
							data={benchmarkRunOptions}
							disabled={benchmarkProjectId == null}
							label={t("training.comparisons.create.tunedBenchmark", "Tuned benchmark run")}
							onChange={setTunedBenchmarkRunId}
							value={tunedBenchmarkRunId}
						/>
					</Group>
				</Stack>

				{canCreate || suggestion == null ? null : (
					<Text c="dimmed" size="xs">
						{t(
							"training.comparisons.create.needsBothEvaluations",
							"Both sides need a finished evaluation before a report can be created.",
						)}
					</Text>
				)}

				<Group justify="flex-end">
					<Button onClick={close} variant="default">
						{t("training.comparisons.create.cancel", "Cancel")}
					</Button>
					<Button disabled={!canCreate} loading={createComparison.isPending} onClick={submit}>
						{t("training.comparisons.create.submit", "Create report")}
					</Button>
				</Group>
			</Stack>
		</DialogShell>
	);
}

/**
 * The node has already moved past the row the operator clicked: a delete of something that is gone answers 404, and a
 * cancel whose evaluation reached a terminal status first answers 409 with the `EvaluationTerminal` code. In both cases
 * the command's intent is already satisfied — reporting it as a failure would blame the operator for a stale list. The
 * mutations refetch on settle, so the row corrects itself and nothing needs to be said. Any other 409 is reported.
 */
function alreadySettled(error: unknown): boolean {
	if (!(error instanceof ApiError)) {
		return false;
	}
	const code = (error.apiProblemDetails as unknown as { code?: unknown } | undefined)?.code;
	return error.statusCode === 404 || (error.statusCode === 409 && code === "EvaluationTerminal");
}

interface EvaluationSideProps {
	label: string;
	modelName: string | null;
	evaluation: EvaluationRun | null;
	pending: boolean;
	onEvaluate: () => void;
	onResume: (evaluationId: string) => void;
}

/**
 * One side of the comparison. The lifecycle controls own their mutations here rather than taking them as props the way
 * resume does: each side is a separate row of the same queue, and a per-row hook is what lets one side report
 * "Cancelling" or a pending delete without the other side's button moving.
 */
function EvaluationSide({ label, modelName, evaluation, pending, onEvaluate, onResume }: EvaluationSideProps) {
	const { t } = useTranslation();
	const { confirm } = useConfirm();
	const cancelEvaluation = useCancelEvaluation();
	const deleteEvaluation = useDeleteEvaluation();

	// The server refuses a cancel outside Queued/Running with a 404, and a delete of anything still queued or running
	// with a 409, so the two controls partition the state machine exactly rather than overlapping on a guess.
	const active = evaluation != null && isEvaluationActive(evaluation.status);
	// There is no `Cancelling` status on the wire: canceling a RUNNING evaluation only signals the executor, which
	// owns the terminal write, so the row keeps reporting `Running` until it settles. The accepted command is local
	// knowledge, and saying so beats showing an unchanged "Scoring" for the seconds it takes to wind down.
	const cancelling = active && cancelEvaluation.isSuccess;
	// A bound evaluation is what a comparison report's deltas are reproduced from, so the server refuses to delete it.
	const bound = evaluation?.comparisonId != null;

	const requestDelete = async (): Promise<void> => {
		if (evaluation == null) {
			return;
		}
		const confirmed = await confirm({
			title: t("training.comparisons.evaluation.deleteConfirmTitle", "Delete this evaluation?"),
			description: t(
				"training.comparisons.evaluation.deleteConfirmBody",
				"Its frozen hold-out membership and every per-sample verdict it scored are removed, and it can no longer be used in a comparison report. The training run, its dataset and the model are untouched.",
			),
			confirmationText: t("training.comparisons.evaluation.delete", "Delete evaluation"),
			cancellationText: t("common.close", "Close"),
		});
		if (!confirmed) {
			return;
		}
		deleteEvaluation.mutate(
			{ path: { evaluationId: evaluation.id }, body: { expectedVersion: evaluation.version } },
			{
				onSuccess: () => toast.success(t("training.comparisons.evaluation.deleted", "The evaluation was deleted.")),
				onError: (error) => {
					if (alreadySettled(error)) {
						return;
					}
					toast.error(
						apiErrorMessage(error, t("training.comparisons.evaluation.deleteFailed", "Could not delete the evaluation.")),
					);
				},
			},
		);
	};

	return (
		<Group gap="sm" justify="space-between">
			<Stack gap={0}>
				<Text size="sm">{label}</Text>
				<Text c="dimmed" size="xs">
					{modelName ?? t("training.comparisons.create.missing", "Not evaluated yet")}
				</Text>
			</Stack>
			{evaluation == null ? (
				<Button disabled={modelName == null} loading={pending} onClick={onEvaluate} size="compact-sm" variant="light">
					{t("training.comparisons.create.evaluate", "Evaluate")}
				</Button>
			) : (
				<Group gap="xs">
					{evaluation.erroredCount > 0 ? (
						<Text c="yellow" size="xs">
							{t(
								"training.comparisons.evaluation.progressErrored",
								"{{scored}} of {{total}} scored, {{passed}} passed ({{errored}} errored)",
								{
									scored: evaluation.scoredCount,
									total: evaluation.totalCount,
									passed: evaluation.passedCount,
									errored: evaluation.erroredCount,
								},
							)}
						</Text>
					) : (
						<Text size="xs">
							{t("training.comparisons.evaluation.progress", "{{scored}} of {{total}} scored, {{passed}} passed", {
								scored: evaluation.scoredCount,
								total: evaluation.totalCount,
								passed: evaluation.passedCount,
							})}
						</Text>
					)}
					<Text c="dimmed" size="xs">
						{cancelling
							? t("training.comparisons.evaluation.cancelling", "Cancelling…")
							: t(`training.comparisons.evaluation.status.${evaluation.status}`, evaluation.status)}
					</Text>
					{evaluation.status === "Failed" && evaluation.scoredCount < evaluation.totalCount ? (
						<Button onClick={() => onResume(evaluation.id)} size="compact-xs" variant="subtle">
							{t("training.comparisons.evaluation.resume", "Resume")}
						</Button>
					) : null}
					{active ? (
						<Button
							color="red"
							disabled={cancelEvaluation.isPending || cancelling}
							loading={cancelEvaluation.isPending}
							onClick={() =>
								cancelEvaluation.mutate(
									{ path: { evaluationId: evaluation.id } },
									{
										onSuccess: () =>
											toast.success(t("training.comparisons.evaluation.cancelRequested", "Cancelling the evaluation.")),
										onError: (error) => {
											if (alreadySettled(error)) {
												return;
											}
											toast.error(
												apiErrorMessage(
													error,
													t("training.comparisons.evaluation.cancelFailed", "Could not cancel the evaluation."),
												),
											);
										},
									},
								)
							}
							size="compact-xs"
							variant="subtle"
						>
							{t("training.comparisons.evaluation.cancel", "Cancel evaluation")}
						</Button>
					) : (
						<DisabledReasonTooltip
							disabled={!bound}
							controlDisabled={bound || deleteEvaluation.isPending}
							label={t(
								"training.comparisons.evaluation.deleteBound",
								"This evaluation is part of a comparison report. Delete the report first.",
							)}
						>
							<Button
								color="red"
								disabled={bound || deleteEvaluation.isPending}
								loading={deleteEvaluation.isPending}
								onClick={() => {
									requestDelete().catch(() => undefined);
								}}
								size="compact-xs"
								variant="subtle"
							>
								{t("training.comparisons.evaluation.delete", "Delete evaluation")}
							</Button>
						</DisabledReasonTooltip>
					)}
				</Group>
			)}
		</Group>
	);
}
