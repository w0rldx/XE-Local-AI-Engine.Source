"""Pure-python helpers for train.py — no torch, no unsloth, no transformers.

They live here so they can be exercised without a GPU or the multi-gigabyte venv: train.py itself imports unsloth
at module scope (an unsloth requirement), which makes the module unimportable anywhere the runtime is not
installed. Everything in this file is data-shape work — dataset filtering, the parts[] to messages mapping, the tool
offer, delimiter extraction — plus the protocol writer and its heartbeat, which is exactly the part worth a test.

Run the checks with ``python3 tools/training/test_trainlib.py``.
"""

import json
import math
import os
import sys
import threading
from typing import Any

CONTRACT_VERSION = 2
CANCELLED_EXIT_CODE = 3
HEARTBEAT_SECONDS = 20

# The heartbeat thread and the main thread both write protocol lines; one lock keeps each line whole.
_WRITE_LOCK = threading.Lock()


def emit(event, **fields):
    """Writes one protocol line in a single write, then flushes: the host's watchdog reads liveness from arrivals."""
    payload = {"event": event}
    payload.update(fields)
    line = json.dumps(payload) + "\n"
    with _WRITE_LOCK:
        sys.stdout.write(line)
        sys.stdout.flush()


class Heartbeat:
    """Emits a heartbeat while a phase produces no other output, until the training loop is armed.

    Loading a 4-bit checkpoint and tokenizing a dataset can both run for minutes in silence. Once the first optimizer
    step begins, the thread goes quiet and only the loop's own callbacks (``beat``) show life: a thread that kept
    beating would hide a step wedged on a CUDA call from the host's inactivity watchdog. A phase change disarms it
    again, so a silent save after training is still covered.
    """

    def __init__(self, emit_event=emit, interval=HEARTBEAT_SECONDS, wait=None):
        self._emit = emit_event
        self._interval = interval
        self._stop = threading.Event()
        # Returns True when the beat must stop; injectable so a test can drive the loop without real time.
        self._wait = wait or self._stop.wait
        self._phase = "loading"
        self._armed = False
        self._thread = threading.Thread(target=self.run, daemon=True)

    def start(self):
        self._thread.start()

    def phase(self, name):
        self._phase = name
        self._armed = False
        self._emit("phase", phase=name)

    def arm(self):
        """From here on only ``beat`` shows life; the thread stays silent until the next phase change."""
        self._armed = True

    def beat(self):
        """Liveness from the training loop itself, on the main thread."""
        self._emit("heartbeat", phase=self._phase)

    def stop(self):
        self._stop.set()

    def run(self):
        while not self._wait(self._interval):
            if not self._armed:
                self._emit("heartbeat", phase=self._phase)


class StepLiveness:
    """The liveness half of train.py's TrainerCallback, mixed in ahead of transformers' base class.

    ``on_substep_end`` fires after each non-final micro-batch of a gradient-accumulation window, ``on_step_end`` after
    every optimizer update, so a beat arrives at least once per micro-batch at any accumulation setting.
    """

    def __init__(self, heartbeat):
        self.heartbeat = heartbeat

    def on_step_begin(self, args, state, control, **kwargs):
        self.heartbeat.arm()

    def on_substep_end(self, args, state, control, **kwargs):
        self.heartbeat.beat()

    def on_step_end(self, args, state, control, **kwargs):
        self.heartbeat.beat()


# Where transformers keeps the named templates that are not the default one, both on disk and under a save
# directory. The stem of each file there becomes a chat_template dict key.
ADDITIONAL_CHAT_TEMPLATES_DIRECTORY = "additional_chat_templates"


class DatasetError(ValueError):
    """A frozen dataset line the trainer cannot use; train.py reports it as the "dataset" error category."""


def load_samples(dataset_path, holdout_sequences):
    """Reads the canonical JSONL, dropping the frozen holdout and every sample labelled as behaviour to avoid.

    Every line is shape-checked here, before the caller loads the base model, so a corrupt or truncated dataset
    fails in seconds with the line number instead of minutes later as an AttributeError.
    """
    with open(dataset_path, encoding="utf-8") as handle:
        records = [_parse_record(line, number) for number, line in enumerate(handle, start=1) if line.strip()]
    return filter_samples(records, holdout_sequences)


def _parse_record(line, number):
    try:
        record = json.loads(line)
    except json.JSONDecodeError as error:
        raise DatasetError(f"line {number} is not valid JSON ({error.msg}).") from None
    if not isinstance(record, dict):
        raise DatasetError(f"line {number} is not a JSON object.")
    parts = record.get("parts")
    if parts is not None and (not isinstance(parts, list) or not all(isinstance(part, dict) for part in parts)):
        raise DatasetError(f"line {number} has a 'parts' value that is not a list of objects.")
    return record


def filter_samples(records, holdout_sequences):
    holdout = set(holdout_sequences or [])
    kept = []
    for record in records:
        if record.get("sequence") in holdout:
            continue
        # A "Bad" sample demonstrates the behaviour to AVOID. Training on it would teach exactly that.
        if record.get("label") == "Bad":
            continue
        if record.get("reviewState") == "Rejected":
            continue
        kept.append(record)
    return kept


def to_messages(record) -> list[dict[str, Any]]:
    """Maps one canonical sample's parts[] onto the chat-template message shape."""
    messages: list[dict[str, Any]] = []
    system = record.get("systemInstructions") or ""
    if system:
        messages.append({"role": "system", "content": system})

    for part in sorted(record.get("parts") or [], key=lambda item: item.get("sequence", 0)):
        kind = part.get("kind")
        if kind == "user":
            messages.append({"role": "user", "content": part.get("content") or ""})
        elif kind == "tool":
            # Arguments travel as a dict, not as a JSON string: a template expecting a mapping renders an escaped
            # string as literal text, which is the silent version of this going wrong.
            assistant = {
                "role": "assistant",
                "tool_calls": [
                    {
                        "type": "function",
                        "function": {
                            "name": part.get("toolName") or "",
                            "arguments": _parse_json(part.get("arguments")),
                        },
                    }
                ],
            }
            if part.get("content"):
                assistant["content"] = part["content"]
            messages.append(assistant)
            result = part.get("result")
            messages.append({"role": "tool", "content": result if isinstance(result, str) else json.dumps(result)})
        else:
            messages.append({"role": "assistant", "content": part.get("content") or ""})

    return messages


def tools_from_config(config):
    """The job's pinned tool offer in the chat-template shape, in the job's order.

    Mirrors what evaluation actually sends llama-server, so a model trains on the same tool block it is later evaluated
    against: ``DeclaredOnlyAIFunction`` degrades a null, blank or unparseable schema to ``{"type": "object"}`` and a
    null description to "", then the OpenAI chat adapter reserializes the parameters (``_wire_parameters``) and writes
    the function's keys as description, name, parameters. Key order matters: the chat template renders the dicts as
    JSON.
    """
    tools = config.get("tools")
    if not isinstance(tools, list) or not all(
        isinstance(tool, dict) and isinstance(tool.get("name"), str) and tool["name"].strip() for tool in tools
    ):
        raise ValueError("The job configuration has no 'tools' list of named tools.")
    return [
        {
            "type": "function",
            "function": {
                "description": tool.get("description") or "",
                "name": tool["name"],
                "parameters": _wire_parameters(_parse_schema(tool.get("parameterSchema"), tool["name"])),
            },
        }
        for tool in tools
    ]


def _wire_parameters(schema):
    """The parameters as evaluation's OpenAI adapter sends them (no strict mode, which evaluation never sets).

    The adapter round-trips the schema through a model with four known keys, matched case-insensitively with the last
    duplicate winning: a missing ``type``, ``required``, ``properties`` or ``additionalProperties`` is filled with
    ``"object"``, ``[]``, ``{}`` or ``false``, a null one of the first three is left out, ``required`` loses duplicates,
    those four come first under their canonical names, and every other keyword follows in its original order. Pinned
    by the C# tests ``EvaluationToolOfferWireTests`` and ``EvaluationToolSchemaShapeWireTests``; the shapes the adapter
    cannot send are refused before a job exists (``ToolSchemaWireCheck``).
    """
    if not isinstance(schema, dict):
        return schema  # No wire shape is pinned for a non-object schema; the adapter's round-trip expects an object.
    known = {"type": "object", "required": [], "properties": {}, "additionalProperties": False}
    rest = {}
    # The members in wire order, duplicates included, so "last wins" means what it means to .NET.
    for key, value in schema.pairs if isinstance(schema, _Pairs) else schema.items():
        # .NET compares the names with OrdinalIgnoreCase, which never maps a non-ASCII character (dotless i, long s)
        # onto ASCII as str.upper does, so only an ASCII key can name one of these keywords.
        canonical = next((name for name in known if key.isascii() and name.upper() == key.upper()), None)
        if canonical is None:
            rest[key] = value
        else:
            known[canonical] = value
    if isinstance(known["required"], list):
        known["required"] = list(dict.fromkeys(known["required"]))  # The adapter reads it into a set.
    wire = {key: value for key, value in known.items() if value is not None or key == "additionalProperties"}
    wire.update(rest)
    return wire


_MAX_SCHEMA_DEPTH = 64  # System.Text.Json's default MaxDepth, which DeclaredOnlyAIFunction parses the schema with.


class _Pairs(dict):
    """A JSON object that also keeps its members as parsed: in order, duplicate names included."""

    def __init__(self, pairs):
        super().__init__(pairs)
        self.pairs = pairs


class _OverflowingNumberError(Exception):
    """A JSON number past the double range; deliberately not a ValueError, so no open-object fallback swallows it."""


def _parse_schema(raw, tool_name):
    if not isinstance(raw, str) or not raw.strip():
        return {"type": "object"}
    try:
        # .NET's JSON parser rejects NaN and Infinity, so DeclaredOnlyAIFunction falls back to the open object too.
        schema = json.loads(
            raw,
            parse_constant=_reject_constant,
            parse_float=_finite_number(float),
            parse_int=_finite_number(int),
            object_pairs_hook=_Pairs,
        )
    except ValueError, RecursionError:  # JSONDecodeError included; RecursionError is nesting far past .NET's limit
        return {"type": "object"}
    except _OverflowingNumberError:
        # Mirrors ToolSchemaWireCheck.OverflowingNumberProblem: .NET sends the literal, llama-server refuses it, and
        # here it would become inf and render as Infinity.
        raise ValueError(
            f"The parameter schema of tool '{tool_name}' cannot be sent to a model: "
            "a number in it is past the double range, which llama-server refuses."
        ) from None
    # Nesting past .NET's limit fails its parse, and DeclaredOnlyAIFunction falls back the same way.
    return {"type": "object"} if _too_deep(schema) else schema


def _too_deep(value, depth=1):
    if isinstance(value, _Pairs):
        children = [child for _, child in value.pairs]
    elif isinstance(value, list):
        children = value
    else:
        return False
    return depth > _MAX_SCHEMA_DEPTH or any(_too_deep(child, depth + 1) for child in children)


def _reject_constant(name):
    raise ValueError(f"{name} is not JSON")


def _finite_number(parse):
    def parse_finite(text):
        # float() of the literal, integers included, is inf exactly where .NET's TryGetDouble is.
        if math.isinf(float(text)):
            raise _OverflowingNumberError(text)
        return parse(text)

    return parse_finite


def render(processing_class, messages, tools=None):
    """One conversation as the trainer sees it: the template's text, no generation prompt.

    With tools offered, a named-template dict's ``tool_use`` entry is chosen explicitly, as llama-server chooses it at
    evaluation: a tokenizer picks it on its own when tools are passed, but the pinned ``ProcessorMixin`` always takes
    ``default``, so a processor-backed model would otherwise train on a different template than it is scored on.
    """
    templates = getattr(processing_class, "chat_template", None)
    named = "tool_use" if tools and isinstance(templates, dict) and "tool_use" in templates else None
    return processing_class.apply_chat_template(
        messages,
        chat_template=named,
        tools=tools or None,
        tokenize=False,
        # Training time: the trailing "assistant turn start" tokens are an inference-time affordance and would
        # pollute the sequence here.
        add_generation_prompt=False,
    )


def count_overlong(lengths, max_seq_length):
    """How many rendered rows are longer than the trainer's window."""
    return sum(1 for length in lengths if length > max_seq_length)


def overlong_problem(lengths, max_seq_length):
    """The "dataset" error for rows longer than the trainer's window, or None when every row fits.

    unsloth_zoo's ``sft_prepare_dataset`` truncates each row to the window, and its ``train_on_responses_only`` then
    drops a row whose labels end up fully masked, so an over-long row is refused up front rather than trained on cut
    short or lost without a trace.
    """
    lengths = list(lengths)
    overlong = count_overlong(lengths, max_seq_length)
    if not overlong:
        return None
    return (
        f"{overlong} of {len(lengths)} samples are longer than the maximum sequence length of {max_seq_length} "
        "tokens; training would truncate them, and drop any whose answer is cut off entirely. Raise the max "
        "sequence length option or shorten those samples."
    )


def check_dataset_lengths(processing_class, texts, max_seq_length):
    """Raises ``DatasetError`` (``overlong_problem``) when a rendered row, tokenized as the trainer will, runs long."""
    problem = overlong_problem(token_lengths(processing_class, texts), max_seq_length)
    if problem:
        raise DatasetError(problem)


def text_tokenizer(processing_class):
    """The text tokenizer unsloth_zoo's ``sft_prepare_dataset`` tokenizes rows with: a processor's inner one."""
    return processing_class.tokenizer if hasattr(processing_class, "tokenizer") else processing_class


def adds_special_tokens(processing_class, texts):
    """Whether the trainer's tokenization adds special tokens to these rendered rows.

    Mirrors unsloth_zoo's ``sft_prepare_dataset``: it turns ``add_special_tokens`` off when the first row already
    starts with the BOS token or the chat template mentions it, so a length counted with the tokenizer's default
    would run one BOS high and refuse a row that fits exactly. BOS and template are read from the processor first,
    then from its inner tokenizer, as it does.
    """
    tokenizer = text_tokenizer(processing_class)
    bos_token = getattr(processing_class, "bos_token", None) or getattr(tokenizer, "bos_token", None)
    if bos_token is None:
        return True
    chat_template = getattr(processing_class, "chat_template", "")
    if chat_template == "" and tokenizer is not processing_class:
        chat_template = getattr(tokenizer, "chat_template", "")
    chat_template = chat_template or ""
    first = texts[0] if texts else None
    return not ((first is not None and first.startswith(bos_token)) or bos_token in chat_template)


def token_lengths(processing_class, texts, batch_size=256):
    """The token count of each rendered row, as the trainer will tokenize it.

    Like ``sft_prepare_dataset``, rows go through the inner text tokenizer unpadded: a multimodal processor's own call
    may pad a batch to its longest row, which would count padding as content. ``texts`` is a plain list:
    transformers' fast tokenizers accept only a str, list or tuple, and a datasets ``Column`` is neither. Tokenized
    in bounded batches so a large dataset never holds every id list at once.
    """
    tokenizer = text_tokenizer(processing_class)
    add_special_tokens = adds_special_tokens(processing_class, texts)
    for start in range(0, len(texts), batch_size):
        encoded = tokenizer(
            text=texts[start : start + batch_size], add_special_tokens=add_special_tokens, padding=False
        )
        yield from (len(ids) for ids in encoded["input_ids"])


TOOL_PROBE_NAME = "get_weather"
TOOL_PROBE_PARAMETER = "probe_city_name"
TOOL_PROBE_ARGUMENT = "Paris, France"
# Declared but never passed in the call, so in the rendered transcript it can only come from the declaration.
TOOL_PROBE_DECLARED_ONLY = "probe_declared_only_units"
_TOOL_PROBE_OFFER = [
    {
        "type": "function",
        "function": {
            "name": TOOL_PROBE_NAME,
            "description": "Get current weather for a location.",
            "parameters": {
                "type": "object",
                "properties": {TOOL_PROBE_PARAMETER: {"type": "string"}, TOOL_PROBE_DECLARED_ONLY: {"type": "string"}},
                "required": [TOOL_PROBE_PARAMETER],
            },
        },
    }
]
# A canonical sample in the shape of a real training row, mapped through to_messages exactly as train.py maps one.
_TOOL_PROBE_ROW = {
    "systemInstructions": "You answer with tools.",
    "parts": [
        {"kind": "user", "sequence": 0, "content": "weather?"},
        {
            "kind": "tool",
            "sequence": 1,
            "toolName": TOOL_PROBE_NAME,
            "arguments": json.dumps({TOOL_PROBE_PARAMETER: TOOL_PROBE_ARGUMENT}),
            "result": "22",
        },
        {"kind": "text", "sequence": 2, "content": "It is 22 degrees."},
    ],
}


def tool_template_problem(render):
    """Why the chat template cannot train on tool use, or None when it renders both halves.

    ``render(messages, tools)`` returns the template's text as train.py renders a row. Not every base template has a
    tool branch, and the silent case is the dangerous one: a template that drops the call trains a model that never
    sees its own call syntax, and one that renders the offer only on a prompt ending with the user turn trains it
    without the pinned declarations it is evaluated against. So the probe is one training-shaped transcript (system,
    user, tool call, tool result, answer), never a generation prompt.
    """
    try:
        rendered = render(to_messages(_TOOL_PROBE_ROW), _TOOL_PROBE_OFFER)
    except Exception as error:  # noqa: BLE001 - any template failure is the same actionable outcome
        return f"The base model's chat template cannot render tool calls: {error}"

    if TOOL_PROBE_ARGUMENT not in rendered:
        return (
            "The base model's chat template silently drops tool calls, so this dataset cannot train it. "
            "Choose a base checkpoint whose template supports tool use."
        )
    if TOOL_PROBE_DECLARED_ONLY not in rendered:
        return (
            "The base model's chat template silently drops the offered tool declarations, so this dataset cannot "
            "train it on the tools it is evaluated with. Choose a base checkpoint whose template supports tool use."
        )
    return None


def delimiter_before(rendered, marker, role_words):
    """The turn delimiter a chat template emitted immediately before ``marker``.

    Hardcoding a per-family guess is how this breaks on the next model: Llama-3, ChatML and Gemma all use different
    markers, and a wrong marker means the loss masking silently trains on the prompts too. Every delimiter in scope
    opens with '<' and names its role right before the content, which is enough to read it back.
    """
    index = rendered.find(marker)
    if index < 0:
        return None
    prefix = rendered[:index]
    role_at = max((prefix.rfind(word) for word in role_words), default=-1)
    if role_at < 0:
        return None
    start = prefix.rfind("<", 0, role_at)
    return prefix[start if start >= 0 else role_at :]


def turn_delimiters(render, tools):
    """The (instruction, response) turn delimiters the loss masking needs, or None when the template has none.

    Rendered with the job's tools, as every real row is: a dict template's ``tool_use`` entry is used only when tools
    are offered, so delimiters read without them can come from a different template. The user marker sits in a
    second exchange because some templates (Llama 3.x) write the tool block into the first user turn.

    The response delimiter is the header every assistant turn shares, read from an earlier turn and from a final turn
    carrying reasoning: Qwen3.x writes ``<think>`` blocks only after the last user turn, empty when there is no
    reasoning, so a marker read from one turn alone would miss every answer rendered the other way and mask it.
    """
    user_marker, earlier_marker, final_marker = "\x01USERCONTENT\x01", "\x01EARLIERANSWER\x01", "\x01FINALANSWER\x01"
    rendered = render(
        [
            {"role": "user", "content": "first question"},
            {"role": "assistant", "content": earlier_marker},
            {"role": "user", "content": user_marker},
            # Reasoning reaches a row inline in the content, as to_messages passes it.
            {"role": "assistant", "content": "<think>\nprobe reasoning\n</think>\n\n" + final_marker},
        ],
        tools,
    )
    instruction = delimiter_before(rendered, user_marker, ("user",))
    # Gemma names the assistant turn "model"; every other family in scope names it "assistant".
    roles = ("assistant", "model")
    earlier = delimiter_before(rendered, earlier_marker, roles) or ""
    final = delimiter_before(rendered, final_marker, roles) or ""
    shared = next(
        (i for i, (a, b) in enumerate(zip(earlier, final, strict=False)) if a != b), min(len(earlier), len(final))
    )
    response = earlier[:shared]
    # A shared prefix cut short of the role name would match every turn's opener, the user's included.
    if not instruction or not any(word in response for word in roles):
        return None
    return instruction, response


def empty_reasoning_scaffold(render, tools, response):
    """What the template writes between the response delimiter and a final answer with no reasoning, or "".

    Qwen3.x inserts an empty ``<think>\\n\\n</think>\\n\\n`` there. The shared header leaves it inside the supervised
    span, so train.py masks it again (unsloth_zoo's ``mask_out_tokens``) rather than teach the model to emit an empty
    block; a row with real reasoning renders different tokens and stays supervised.
    """
    marker = "\x01PLAINANSWER\x01"
    rendered = render([{"role": "user", "content": "question"}, {"role": "assistant", "content": marker}], tools)
    prefix = rendered[: max(rendered.find(marker), 0)]
    at = prefix.rfind(response)
    return prefix[at + len(response) :] if at >= 0 else ""


def tool_call_supervision_problem(processing_class, mask):
    """Why the loss masking would not train on a tool call, or None when the probe call's name and arguments are.

    ``mask`` is the trainer's own labelling function: unsloth_zoo's ``train_on_responses_only`` built with the run's
    delimiters and ``return_function=True``. Delimiters are read from text answers, and a template can open a tool
    call with a different header (gpt-oss: ``<|start|>assistant to=functions.x``, answers on the final channel), so
    the probe transcript is tokenized as a row is and the call must land inside one supervised run; otherwise the
    run would train every answer and silently none of the calls.
    """
    rendered = render(processing_class, to_messages(_TOOL_PROBE_ROW), _TOOL_PROBE_OFFER)
    tokenizer = text_tokenizer(processing_class)
    ids = tokenizer(
        text=[rendered], add_special_tokens=adds_special_tokens(processing_class, [rendered]), padding=False
    )["input_ids"][0]
    labels = mask({"input_ids": [ids]})["labels"][0]
    runs, run = [], []
    for token, label in zip(ids, labels, strict=True):
        if label != -100:
            run.append(token)
        elif run:
            runs.append(run)
            run = []
    runs.append(run)
    if any(TOOL_PROBE_NAME in text and TOOL_PROBE_ARGUMENT in text for text in map(tokenizer.decode, runs)):
        return None
    return (
        "The loss masking read from the base model's chat template does not train on tool calls: the template writes "
        "them outside the assistant turns it masks for, so this dataset would train the answers but never the calls. "
        "Choose a base checkpoint whose template supports tool use."
    )


def assert_safe_chat_template_names(tokenizer, source_dir=None):
    """Rejects chat-template names that ``save_pretrained`` would write outside its own save directory.

    Mirrors the upstream fix for CVE-2026-9856 (transformers PR #46191, released in 5.10.0), which this repo cannot
    take: unsloth caps transformers at 5.5.0, so the pin in tools/training/pyproject.toml cannot move. Both
    ``PreTrainedTokenizerBase.save_pretrained`` and ``ProcessorMixin.save_pretrained`` use each ``chat_template``
    dict key verbatim as a ``<key>.jinja`` filename, and the keys come from the base repo's own
    tokenizer_config.json, so a user-supplied Hub checkpoint carrying a key like ``../../evil`` writes attacker
    content anywhere the trainer can reach. Upstream rejects a name whose resolved path leaves the template
    directory; requiring a plain filename is the same rule, stricter and with no filesystem lookup. Delete this
    once the pin can reach transformers >= 5.10.0.
    """
    template = getattr(tokenizer, "chat_template", None)
    if isinstance(template, dict):
        for name in template:
            _reject_unsafe_template_name(name, "the checkpoint's chat_template")

    if not source_dir:
        return
    # The file-based variant of the same input: each file here is loaded as a template named after its stem.
    directory = os.path.join(source_dir, ADDITIONAL_CHAT_TEMPLATES_DIRECTORY)
    if os.path.isdir(directory):
        for entry in sorted(os.listdir(directory)):
            _reject_unsafe_template_name(os.path.splitext(entry)[0], directory)


def _reject_unsafe_template_name(name, source):
    safe = (
        isinstance(name, str)
        and name not in {"", ".", ".."}
        and not any(character in name for character in ("/", "\\", "\x00"))
        and not os.path.isabs(name)
        and os.path.basename(name) == name
    )
    if safe:
        return
    # The name is attacker-controlled: repr() escapes control characters, and the length is capped so a huge key
    # cannot flood the host's log through the error protocol line.
    raise ValueError(
        f"Refusing to save a checkpoint: chat template name {str(name)[:60]!r} from {source} is not a plain "
        "filename and could write outside the run directory (CVE-2026-9856)."
    )


def _parse_json(raw):
    try:
        parsed = json.loads(raw or "{}")
    except json.JSONDecodeError:
        return {}
    return parsed if isinstance(parsed, dict) else {}
