"""QLoRA supervised fine-tuning for one training run.

Input is a single ``job.json`` (see ``TrainingJobConfigV1`` on the C# side); output is a LoRA adapter plus its
tokenizer in ``outputDir``, and a JSON-lines protocol on stdout that the host parses.

The protocol (contract version 2). One JSON object per line; the host ignores every line that is not one, because
importing unsloth and torch prints banner text this script does not control:

    {"event": "handshake", "contractVersion": 2, ...versions}
    {"event": "phase",     "phase": "loading" | "tokenizing" | "training" | "saving"}
    {"event": "progress",  "step", "totalSteps", "epoch", "loss", "lr", "vramBytes"}
    {"event": "heartbeat", "phase"}       -- every 20 s until the first optimizer step and while saving; in between,
                                             once per micro-batch from the training loop itself
    {"event": "artifact",  "kind": "HfAdapterDir", "path"}
    {"event": "done",      "cancelled": bool}
    {"event": "error",     "category", "message"}

Exit status: 0 on success, 3 on a cooperative SIGTERM stop (so the host records Cancelled rather than Failed),
1 on any error.
"""

# Import order matters: unsloth patches transformers/TRL at import time and warns loudly if it is imported after
# them. This is an unsloth requirement, not a style preference.
import unsloth  # noqa: F401  isort:skip

import argparse
import json
import os
import signal
import sys
import threading
import traceback

from trl import SFTConfig

from trainlib import (
    CANCELLED_EXIT_CODE,
    CONTRACT_VERSION,
    DatasetError,
    Heartbeat,
    StepLiveness,
    assert_safe_chat_template_names,
    check_dataset_lengths,
    emit,
    empty_reasoning_scaffold,
    load_samples,
    render,
    to_messages,
    tool_call_supervision_problem,
    tool_template_problem,
    tools_from_config,
    turn_delimiters,
)

# LoRA targets for every Llama-architecture model this feature supports (Llama, Qwen, SmolLM, Mistral): the four
# attention projections plus the three MLP projections. The names are shared across the family.
TARGET_MODULES = [
    "q_proj",
    "k_proj",
    "v_proj",
    "o_proj",
    "gate_proj",
    "up_proj",
    "down_proj",
]


class TrainingConfig(SFTConfig):
    def get_warmup_steps(self, num_training_steps):
        # Linear warmup starts at zero, so warming up the only update leaves every adapter unchanged.
        return 0 if num_training_steps == 1 else super().get_warmup_steps(num_training_steps)


def fail(category, message):
    emit("error", category=category, message=message)
    sys.exit(1)


def read_config(path):
    with open(path, encoding="utf-8") as handle:
        config = json.load(handle)
    if config.get("contractVersion") != CONTRACT_VERSION:
        fail("contract", "The job configuration contract version is not supported by this trainer.")
    return config


def verify_tool_template(tokenizer):
    """Fails fast when the template drops a tool call or the tool offer (``trainlib.tool_template_problem``)."""
    problem = tool_template_problem(lambda messages, tools: render(tokenizer, messages, tools))
    if problem:
        fail("template", problem)


def derive_delimiters(tokenizer, tools):
    """Reads the instruction/response turn delimiters out of the model's OWN chat template, as the rows render it."""
    delimiters = turn_delimiters(lambda messages, offer: render(tokenizer, messages, offer), tools)
    if not delimiters:
        fail(
            "template",
            "The base model's chat template has no recognisable turn delimiters, so loss masking cannot be applied.",
        )
    return delimiters


def main():
    parser = argparse.ArgumentParser(description="QLoRA supervised fine-tuning for one training run.")
    parser.add_argument("--config", required=True, help="Path to the run's job.json.")
    arguments = parser.parse_args()

    config = read_config(arguments.config)
    options = config.get("options") or {}
    output_dir = config["outputDir"]

    import torch
    from datasets import Dataset
    from transformers import TrainerCallback
    from trl import SFTTrainer
    from unsloth import FastLanguageModel, is_bfloat16_supported
    from unsloth.chat_templates import train_on_responses_only

    emit(
        "handshake",
        contractVersion=CONTRACT_VERSION,
        torch=torch.__version__,
        cuda=torch.version.cuda,
        device=torch.cuda.get_device_name(0) if torch.cuda.is_available() else None,
    )

    # The dataset is read and shape-checked before the base model loads: that load takes minutes and gigabytes of
    # VRAM, and a corrupt dataset must not cost either. DatasetError and a decode error are both ValueErrors.
    try:
        records = load_samples(config["datasetPath"], config.get("holdoutSequences"))
    except (OSError, ValueError) as error:
        fail("dataset", str(error)[:1000] or type(error).__name__)
    if not records:
        fail("dataset", "Every sample in the frozen dataset was excluded; there is nothing to train on.")
    try:
        tools = tools_from_config(config)
    except ValueError as error:
        fail("contract", str(error))

    cancelled = threading.Event()

    def handle_sigterm(_signum, _frame):
        # Cooperative: the trainer finishes the current step and saves. Raising here would produce a traceback exit
        # and lose the adapter, which is why the host sends SIGTERM rather than SIGKILL for an operator cancel.
        cancelled.set()

    signal.signal(signal.SIGTERM, handle_sigterm)

    heartbeat = Heartbeat()
    heartbeat.start()
    try:
        heartbeat.phase("loading")
        max_seq_length = int(options.get("maxSeqLength", 2048))
        model, tokenizer = FastLanguageModel.from_pretrained(
            model_name=config["basePath"],
            max_seq_length=max_seq_length,
            # None auto-selects bf16 on Ampere and later; forcing it would break an older card for no gain.
            dtype=None,
            load_in_4bit=True,
            local_files_only=True,
        )

        # Before anything is written: the base checkpoint is a user-supplied Hugging Face repo, and its chat
        # template names reach save_pretrained as filenames. Checked at load time so the run fails here rather
        # than after an hour of training.
        assert_safe_chat_template_names(tokenizer, config["basePath"])

        model = FastLanguageModel.get_peft_model(
            model,
            r=int(options.get("loraR", 16)),
            target_modules=TARGET_MODULES,
            lora_alpha=int(options.get("loraAlpha", 16)),
            lora_dropout=float(options.get("loraDropout", 0)),
            bias="none",
            # "unsloth", not True: this selects unsloth's offloaded checkpointing kernel, which is the whole reason
            # this stack fits a long sequence at all.
            use_gradient_checkpointing="unsloth",
            random_state=int(options.get("seed", 3407)),
            use_rslora=False,
            loftq_config=None,
        )

        heartbeat.phase("tokenizing")
        # A template with no tool branch is a problem for any run that offers tools: every row renders the offer.
        if tools:
            verify_tool_template(tokenizer)
        # After the tool check, so a template that cannot render tools fails as "template" rather than here.
        instruction_part, response_part = derive_delimiters(tokenizer, tools)
        scaffold = empty_reasoning_scaffold(lambda m, offer: render(tokenizer, m, offer), tools, response_part)
        # One set of arguments for the probe below and the trainer's masking, so the probe tests what trains.
        masking = {
            "instruction_part": instruction_part,
            "response_part": response_part,
            "mask_out_tokens": [scaffold] if scaffold else None,
        }
        if tools:
            mask = train_on_responses_only(None, tokenizer=tokenizer, return_function=True, **masking)
            problem = tool_call_supervision_problem(tokenizer, mask)
            if problem:
                fail("template", problem)
        texts = [render(tokenizer, to_messages(record), tools) for record in records]
        try:
            check_dataset_lengths(tokenizer, texts, max_seq_length)
        except DatasetError as error:
            fail("dataset", str(error))
        dataset = Dataset.from_dict({"text": texts})

        class ProgressCallback(StepLiveness, TrainerCallback):
            def on_log(self, args, state, control, logs=None, **kwargs):
                if not logs:
                    return
                payload = {
                    "step": int(state.global_step),
                    "totalSteps": int(state.max_steps or 0),
                    "epoch": float(state.epoch) if state.epoch is not None else None,
                    "loss": logs.get("loss"),
                    "lr": logs.get("learning_rate"),
                }
                if torch.cuda.is_available():
                    payload["vramBytes"] = int(torch.cuda.memory_reserved())
                emit("progress", **payload)

            def on_step_end(self, args, state, control, **kwargs):
                super().on_step_end(args, state, control, **kwargs)
                if cancelled.is_set():
                    # A latch: transformers never unsets it, and the loop breaks after this step completes.
                    control.should_training_stop = True
                return control

        trainer = SFTTrainer(
            model=model,
            # TRL 0.24 renamed this from `tokenizer`; passing the old name is silently ignored.
            processing_class=tokenizer,
            train_dataset=dataset,
            args=TrainingConfig(
                output_dir=os.path.join(config["workDir"], "trainer"),
                per_device_train_batch_size=int(options.get("perDeviceTrainBatchSize", 2)),
                gradient_accumulation_steps=int(options.get("gradientAccumulationSteps", 4)),
                learning_rate=float(options.get("learningRate", 2e-4)),
                # transformers 5 removed `warmup_ratio`; a float `warmup_steps` below 1 is the same ratio of total steps
                # (the host bounds warmupRatio to [0, 0.5]).
                warmup_steps=float(options.get("warmupRatio", 0.03)),
                num_train_epochs=int(options.get("epochs", 1)),
                optim=options.get("optimizer", "adamw_8bit"),
                seed=int(options.get("seed", 3407)),
                logging_steps=1,
                bf16=is_bfloat16_supported(),
                fp16=not is_bfloat16_supported(),
                max_length=max_seq_length,
                # Packing groups several conversations into one block, which scrambles the turn boundaries the loss
                # masking below depends on.
                packing=False,
                dataset_text_field="text",
                report_to="none",
                # The adapter is saved explicitly below and the work dir is deleted afterwards; a default checkpoint
                # write (every 500 steps and at the end) would run silent while the heartbeat thread is armed.
                save_strategy="no",
                # Live-found: `datasets` defaults num_proc from the CPU count and forks a multiprocessing Manager for
                # tokenization; inside this sandboxed, CUDA-initialized process the forked child dies (EOFError on the
                # manager pipe). One process is correct here - the datasets are small and the model is
                # already on the GPU.
                dataset_num_proc=1,
            ),
            callbacks=[ProgressCallback(heartbeat)],
        )

        # Masks everything except the assistant response spans to -100, and the template's empty reasoning scaffold
        # inside them. Applied AFTER construction so it operates on the already-tokenized dataset regardless of how
        # TRL templated it.
        trainer = train_on_responses_only(trainer, **masking)

        heartbeat.phase("training")
        trainer.train()

        heartbeat.phase("saving")
        model.save_pretrained(output_dir)
        tokenizer.save_pretrained(output_dir)
        emit("artifact", kind="HfAdapterDir", path=output_dir)
        emit("done", cancelled=cancelled.is_set())
    except SystemExit:
        raise
    except Exception as error:  # noqa: BLE001 - every failure has to reach the host as one protocol line
        # str(EOFError()) is "" - an empty message would leave the host with a failed run and no visible reason,
        # so the exception type is the floor.
        message = str(error).strip() or type(error).__name__
        emit("error", category=type(error).__name__, message=message[:1000])
        traceback.print_exc(file=sys.stderr)
        sys.exit(1)
    finally:
        heartbeat.stop()

    sys.exit(CANCELLED_EXIT_CODE if cancelled.is_set() else 0)


if __name__ == "__main__":
    main()
