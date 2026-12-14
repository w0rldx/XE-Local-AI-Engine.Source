"""Self-checks for the pure-python trainer helpers. Run: ``python3 tools/training/test_trainlib.py``.

Deliberately assert-based with no framework: this file has to run inside the sandboxed training venv, which pins
exactly the packages the trainer needs and nothing else.
"""

import contextlib
import itertools
import json
import math
import os
import sys
import tempfile
import types
from unittest import mock

from trainlib import (
    CONTRACT_VERSION,
    DatasetError,
    Heartbeat,
    StepLiveness,
    adds_special_tokens,
    assert_safe_chat_template_names,
    check_dataset_lengths,
    count_overlong,
    delimiter_before,
    emit,
    empty_reasoning_scaffold,
    filter_samples,
    load_samples,
    overlong_problem,
    render,
    to_messages,
    token_lengths,
    tool_call_supervision_problem,
    tool_template_problem,
    tools_from_config,
    turn_delimiters,
)

SAMPLE = {
    "schemaVersion": 2,
    "sampleId": "00000000-0000-0000-0000-000000000001",
    "sequence": 0,
    "kind": "tool-call",
    "label": "Good",
    "reviewState": "Approved",
    "systemInstructions": "You call tools.",
    "parts": [
        {"kind": "user", "sequence": 0, "content": "read the readme"},
        {
            "kind": "tool",
            "sequence": 1,
            "toolCallId": "generated-1",
            "toolName": "read_file",
            "arguments": '{"path":"README.md"}',
            "result": "# Title",
            "isError": False,
        },
        {"kind": "text", "sequence": 2, "content": "Here is the readme."},
    ],
}


def test_version_and_stable_id_metadata_are_tolerated_and_preserved():
    kept = filter_samples([SAMPLE], [])

    assert kept[0]["schemaVersion"] == 2
    assert kept[0]["sampleId"] == SAMPLE["sampleId"]
    assert to_messages(kept[0])[1]["content"] == "read the readme"


def test_filter_drops_holdout_bad_and_rejected():
    records = [
        SAMPLE,
        dict(SAMPLE, sequence=1),
        dict(SAMPLE, sequence=2, label="Bad"),
        dict(SAMPLE, sequence=3, reviewState="Rejected"),
    ]

    kept = filter_samples(records, [1])

    assert [record["sequence"] for record in kept] == [0], kept


def test_parts_map_to_messages_with_a_dict_argument():
    messages = to_messages(SAMPLE)

    assert [message["role"] for message in messages] == ["system", "user", "assistant", "tool", "assistant"], messages
    call = messages[2]["tool_calls"][0]
    assert call["function"]["name"] == "read_file"
    # A dict, never a JSON string: a template expecting a mapping renders the string form as literal text.
    assert call["function"]["arguments"] == {"path": "README.md"}, call
    assert messages[3]["content"] == "# Title"
    assert messages[4]["content"] == "Here is the readme."


def test_unparseable_arguments_degrade_to_an_empty_object():
    broken = dict(SAMPLE, parts=[dict(SAMPLE["parts"][1], arguments="{not json")])

    # [0] is the system turn; the tool call is the assistant turn after it.
    call = to_messages(broken)[1]["tool_calls"][0]

    assert call["function"]["arguments"] == {}, call


READ_FILE_SCHEMA = {
    "type": "object",
    "properties": {"path": {"type": "integer", "description": "Line"}},
    "required": [],
}


def test_tools_render_the_pinned_schemas_in_job_order():
    config = {
        "tools": [
            {"name": "write_file", "description": "Writes.", "parameterSchema": None},
            {"name": "read_file", "description": None, "parameterSchema": json.dumps(READ_FILE_SCHEMA)},
            {"name": "blank", "description": "", "parameterSchema": "  "},
            {"name": "broken", "description": "x", "parameterSchema": "{not json"},
        ]
    }

    tools = tools_from_config(config)

    assert [tool["type"] for tool in tools] == ["function"] * 4, tools
    functions = [tool["function"] for tool in tools]
    assert [function["name"] for function in functions] == ["write_file", "read_file", "blank", "broken"]
    # The schema as pinned, closed the way evaluation's adapter closes it: no key rebuilt as a string, none forced
    # into "required".
    assert functions[1]["parameters"] == {**READ_FILE_SCHEMA, "additionalProperties": False}, functions[1]
    assert functions[1]["description"] == ""
    assert functions[0]["description"] == "Writes."
    # Null, blank and unparseable schemas degrade to an open object, as DeclaredOnlyAIFunction does, then the adapter
    # fills in the rest.
    assert [functions[index]["parameters"] for index in (0, 2, 3)] == [EMPTY_WIRE_PARAMETERS] * 3
    assert tools_from_config({"tools": []}) == []


EMPTY_WIRE_PARAMETERS = {"type": "object", "required": [], "properties": {}, "additionalProperties": False}


def test_non_standard_number_literals_degrade_to_an_open_object():
    # Python's json accepts these; .NET's JsonDocument rejects them, so DeclaredOnlyAIFunction offers an open object.
    for raw in ('{"type": "object", "maximum": NaN}', '{"minimum": -Infinity}', "Infinity"):
        tools = tools_from_config({"tools": [{"name": "f", "parameterSchema": raw}]})
        assert tools[0]["function"]["parameters"] == EMPTY_WIRE_PARAMETERS, (raw, tools)


# Lockstep with the C# EvaluationToolOfferWireTests.EvaluationOffer_ReachesTheWireInTheShapeTrainingRenders: the same
# fixtures and the same literals, captured from what evaluation's real client sent. Change both together.
WIRE_FIXTURES = [
    (
        "null_schema",
        None,
        None,
        '{"type":"function","function":{"description":"","name":"null_schema","parameters":{"type":"object","required":[],"properties":{},"additionalProperties":false}}}',
    ),
    (
        "blank_schema",
        "Blank.",
        "   ",
        '{"type":"function","function":{"description":"Blank.","name":"blank_schema","parameters":{"type":"object","required":[],"properties":{},"additionalProperties":false}}}',
    ),
    (
        "open_object",
        "Open.",
        '{"type":"object"}',
        '{"type":"function","function":{"description":"Open.","name":"open_object","parameters":{"type":"object","required":[],"properties":{},"additionalProperties":false}}}',
    ),
    (
        "declared",
        "Weather.",
        '{"type":"object","properties":{"city":{"type":"string"},"days":{"type":"integer"}},"required":["city"]}',
        '{"type":"function","function":{"description":"Weather.","name":"declared","parameters":{"type":"object","required":["city"],"properties":{"city":{"type":"string"},"days":{"type":"integer"}},"additionalProperties":false}}}',
    ),
    (
        "additional_true",
        "Extra.",
        '{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":true}',
        '{"type":"function","function":{"description":"Extra.","name":"additional_true","parameters":{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":true}}}',
    ),
    (
        "nested",
        "Nested.",
        '{"type":"object","properties":{"filter":{"type":"object","properties":{"tag":{"type":"string"}}}},"required":["filter"]}',
        '{"type":"function","function":{"description":"Nested.","name":"nested","parameters":{"type":"object","required":["filter"],"properties":{"filter":{"type":"object","properties":{"tag":{"type":"string"}}}},"additionalProperties":false}}}',
    ),
    (
        "enum",
        "Unit.",
        '{"type":"object","properties":{"unit":{"type":"string","enum":["c","f"]}},"required":["unit"]}',
        '{"type":"function","function":{"description":"Unit.","name":"enum","parameters":{"type":"object","required":["unit"],"properties":{"unit":{"type":"string","enum":["c","f"]}},"additionalProperties":false}}}',
    ),
    (
        "annotated",
        "Lookup.",
        '{"description":"By id.","type":"object","properties":{"id":{"type":"string"}}}',
        '{"type":"function","function":{"description":"Lookup.","name":"annotated","parameters":{"type":"object",'
        '"required":[],"properties":{"id":{"type":"string"}},"additionalProperties":false,"description":"By id."}}}',
    ),
    (
        "untyped",
        "Untyped.",
        '{"properties":{"x":{"type":"string"}}}',
        '{"type":"function","function":{"description":"Untyped.","name":"untyped","parameters":{"type":"object","required":[],"properties":{"x":{"type":"string"}},"additionalProperties":false}}}',
    ),
]


def test_tools_render_exactly_what_evaluation_sends():
    config = {
        "tools": [
            {"name": name, "description": description, "parameterSchema": schema}
            for name, description, schema, _ in WIRE_FIXTURES
        ]
    }

    # Compact, key order kept: the chat template renders these dicts as JSON, so order is part of the prompt.
    rendered = [json.dumps(tool, separators=(",", ":")) for tool in tools_from_config(config)]

    assert rendered == [wire for *_, wire in WIRE_FIXTURES], rendered


_OPEN_OBJECT_WIRE = '{"type":"object","required":[],"properties":{},"additionalProperties":false}'

# Lockstep with the C# EvaluationToolSchemaShapeWireTests.Shapes: every shape the adapter sends, with the same literals.
# The shapes it throws on are refused by ToolSchemaWireCheck and never reach a job. The 5000-deep shape is Python-only:
# it pins that nesting past the parser's own recursion limit degrades too instead of raising.
SCHEMA_SHAPE_WIRE = [
    ("null", "null"),
    ('{"type":"string"}', '{"type":"string","required":[],"properties":{},"additionalProperties":false}'),
    ('{"type":null}', '{"required":[],"properties":{},"additionalProperties":false}'),
    (
        '{"type":"object","required":["q",null],"properties":{"q":{"type":"string"}}}',
        '{"type":"object","required":["q",null],"properties":{"q":{"type":"string"}},"additionalProperties":false}',
    ),
    (
        '{"type":"object","required":["q","q"],"properties":{"q":{"type":"string"}}}',
        '{"type":"object","required":["q"],"properties":{"q":{"type":"string"}},"additionalProperties":false}',
    ),
    (
        '{"type":"object","properties":{"q":{"type":"string"}},"required":null}',
        '{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":false}',
    ),
    (
        '{"type":"object","properties":{"q":true}}',
        '{"type":"object","required":[],"properties":{"q":true},"additionalProperties":false}',
    ),
    ('{"type":"object","properties":null}', '{"type":"object","required":[],"additionalProperties":false}'),
    (
        '{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":{"type":"string"}}',
        '{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":{"type":"string"}}',
    ),
    (
        '{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":"no"}',
        '{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":"no"}',
    ),
    (
        '{"type":"object","properties":{"q":{"type":"string"}},"additionalProperties":null}',
        '{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":null}',
    ),
    (
        '{"type":"object","properties":{"tags":{"type":"object","additionalProperties":{"type":"string"}}}}',
        '{"type":"object","required":[],"properties":{"tags":{"type":"object","additionalProperties":{"type":"string"}}},'
        '"additionalProperties":false}',
    ),
    (
        '{"Description":"d","Type":"string","Properties":{"q":{}},"Required":["q"],"AdditionalProperties":true}',
        '{"type":"string","required":["q"],"properties":{"q":{}},"additionalProperties":true,"Description":"d"}',
    ),
    (
        '{"type":"object","TYPE":"string","properties":{"a":{}},"PROPERTIES":{"b":{}}}',
        '{"type":"string","required":[],"properties":{"b":{}},"additionalProperties":false}',
    ),
    (
        '{"type":"object","properties":{"q":{"type":"string"},"q":{"type":"integer"}}}',
        '{"type":"object","required":[],"properties":{"q":{"type":"integer"}},"additionalProperties":false}',
    ),
    (
        '{"type":"object","title":"a","title":"b"}',
        '{"type":"object","required":[],"properties":{},"additionalProperties":false,"title":"b"}',
    ),
    (
        '{"type":"object","$schema":"http://json-schema.org/draft-07/schema#","x-extra":{"a":1}}',
        '{"type":"object","required":[],"properties":{},"additionalProperties":false,'
        '"$schema":"http://json-schema.org/draft-07/schema#","x-extra":{"a":1}}',
    ),
    ("{}", '{"type":"object","required":[],"properties":{},"additionalProperties":false}'),
    (
        '{"type":"object","TYPE":"array","type":"string"}',
        '{"type":"string","required":[],"properties":{},"additionalProperties":false}',
    ),
    (
        '{"title":"a","type":"object","x-a":1,"title":"b"}',
        '{"type":"object","required":[],"properties":{},"additionalProperties":false,"title":"b","x-a":1}',
    ),
    # A dotless i (written I here) upper-cases to a keyword in Python but names none in .NET.
    (
        '{"type":"object","requIred":["q"],"properties":{"q":{"type":"string"}}}'.replace("I", chr(0x131)),
        '{"type":"object","required":[],"properties":{"q":{"type":"string"}},"additionalProperties":false,"requIred":["q"]}'.replace(
            "I", chr(92) + "u0131"
        ),
    ),
    # Nesting: the root object is level 1; past System.Text.Json's default MaxDepth (64) the schema is the open object.
    (
        '{"type":"object","x-deep":' + "[" * 63 + "]" * 63 + "}",
        '{"type":"object","required":[],"properties":{},"additionalProperties":false,"x-deep":'
        + "[" * 63
        + "]" * 63
        + "}",
    ),
    ('{"type":"object","x-deep":' + "[" * 64 + "]" * 64 + "}", _OPEN_OBJECT_WIRE),
    ('{"type":"object","x-deep":' + "[" * 5000 + "]" * 5000 + "}", _OPEN_OBJECT_WIRE),
    # Blank and unparseable schemas fall back to the open object.
    ("", _OPEN_OBJECT_WIRE),
    ("  ", _OPEN_OBJECT_WIRE),
    ("{not json", _OPEN_OBJECT_WIRE),
]


def test_wire_parameters_matches_the_adapter():
    config = {"tools": [{"name": "probe", "parameterSchema": schema} for schema, _ in SCHEMA_SHAPE_WIRE]}

    rendered = [json.dumps(tool["function"]["parameters"], separators=(",", ":")) for tool in tools_from_config(config)]

    for (schema, wire), actual in zip(SCHEMA_SHAPE_WIRE, rendered, strict=True):
        assert actual == wire, (schema, actual)


# The same literal as EvaluationToolSchemaShapeWireTests.OverflowingNumbers: the adapter sends it as written, the
# overflowing-number rule refuses it there, and llama-server's parser would reject it at evaluation.
_OVERFLOWING_NUMBERS = (
    '{"type":"object","properties":{"n":{"type":"number","maximum":1e400,"minimum":-1E+400}},"x-big":'
    + "1"
    + "0" * 400
    + "}"
)


def test_a_schema_with_a_number_past_the_double_range_is_refused_not_trained_as_infinity():
    for schema in (_OVERFLOWING_NUMBERS, '{"type":"object","maximum":1e400}', '{"type":"object","x":[[{"y":1e309}]]}'):
        try:
            tools_from_config({"tools": [{"name": "probe", "parameterSchema": schema}]})
        except ValueError as error:
            assert str(error) == (
                "The parameter schema of tool 'probe' cannot be sent to a model: "
                "a number in it is past the double range, which llama-server refuses."
            ), error
            continue
        raise AssertionError(f"accepted {schema[:80]!r}")


def test_numbers_within_the_double_range_keep_their_value():
    schema = (
        '{"type":"object","maximum":1.7976931348623157e308,"minimum":-1e-400,"x-exact":12345678901234567890123456789}'
    )

    [tool] = tools_from_config({"tools": [{"name": "probe", "parameterSchema": schema}]})

    wire = tool["function"]["parameters"]
    assert wire["maximum"] == 1.7976931348623157e308, wire
    assert wire["minimum"] == 0.0, wire
    assert wire["x-exact"] == 12345678901234567890123456789, wire


def test_wire_parameters_never_maps_a_unicode_look_alike_onto_a_keyword():
    # Python upper-cases a long s to S; .NET's OrdinalIgnoreCase does not (pinned in EvaluationToolSchemaShapeWireTests,
    # whose escaped output differs from json.dumps only in hex case).
    long_s = chr(0x17F)
    schema = {"type": "object", "propertie" + long_s: {"q": {}}, "additionalPropertie" + long_s: True}

    [tool] = tools_from_config({"tools": [{"name": "probe", "parameterSchema": json.dumps(schema)}]})
    wire = tool["function"]["parameters"]

    assert wire["properties"] == {}, wire
    assert wire["additionalProperties"] is False, wire
    assert wire["propertie" + long_s] == {"q": {}}, wire
    assert wire["additionalPropertie" + long_s] is True, wire


def test_a_job_without_a_tools_list_is_refused():
    for config in ({}, {"tools": None}, {"tools": [{"description": "no name"}]}, {"tools": [{"name": " "}]}):
        try:
            tools_from_config(config)
        except ValueError:
            continue
        raise AssertionError(f"accepted {config!r}")


def test_rows_longer_than_the_window_are_counted():
    assert count_overlong([10, 2048, 2049, 4000], 2048) == 2
    assert count_overlong([], 2048) == 0


_BOS = "<s>"


class _CountingTokenizer:
    """One token per space-separated word, plus a BOS when special tokens are on; rejects what a fast tokenizer does."""

    def __init__(self, bos_token=_BOS, chat_template=""):
        self.bos_token = bos_token
        self.chat_template = chat_template
        self.calls = []

    def __call__(self, text, add_special_tokens=True, padding=False):
        # transformers 5 fast tokenizers raise on anything but a str, list or tuple (a datasets Column included).
        if not isinstance(text, (str, list, tuple)):
            raise ValueError(f"text input must be of type str, list or tuple, got {type(text).__name__}")
        self.calls.append((type(text), len(text), add_special_tokens))
        bos = [0] if add_special_tokens else []
        ids = [bos + [1] * len(row.split()) for row in text]
        if padding:
            longest = max(len(row) for row in ids)
            ids = [row + [9] * (longest - len(row)) for row in ids]
        return {"input_ids": ids}


class _PaddingProcessor:
    """A multimodal processor: its own call pads the batch to the longest row; the rows' text tokenizer sits inside."""

    def __init__(self, tokenizer, bos_token=None, chat_template=""):
        self.tokenizer = tokenizer
        self.bos_token = bos_token
        self.chat_template = chat_template

    def __call__(self, text, add_special_tokens=True, padding=True):
        return self.tokenizer(text, add_special_tokens=add_special_tokens, padding=True)


class _Column:
    """Stands in for a datasets 4.x Column: iterable, but not a list."""

    def __init__(self, rows):
        self.rows = rows

    def __iter__(self):
        return iter(self.rows)


def test_lengths_tokenize_plain_lists_in_bounded_batches():
    tokenizer = _CountingTokenizer()

    lengths = list(token_lengths(tokenizer, ["a b", "a", "a b c"], batch_size=2))

    assert lengths == [3, 2, 4], lengths
    assert tokenizer.calls == [(list, 2, True), (list, 1, True)], tokenizer.calls
    try:
        tokenizer(_Column(["a"]))
    except ValueError:
        return
    raise AssertionError("the fake tokenizer accepted a Column, so it does not prove the list call shape")


def test_an_exact_fit_row_passes_and_one_token_more_is_refused_when_the_text_carries_bos():
    # The rendered rows already start with BOS, so the trainer tokenizes without special tokens; counting with the
    # default would add a second BOS and refuse the exact fit.
    tokenizer = _CountingTokenizer()
    exact, over = "<s> " + " ".join(["w"] * 7), "<s> " + " ".join(["w"] * 8)

    assert count_overlong(token_lengths(tokenizer, [exact]), 8) == 0
    assert count_overlong(token_lengths(tokenizer, [exact, over]), 8) == 1
    assert {add for _, _, add in tokenizer.calls} == {False}, tokenizer.calls


def test_special_tokens_follow_the_trainer_policy():
    assert adds_special_tokens(_CountingTokenizer(), ["plain"])
    assert not adds_special_tokens(_CountingTokenizer(), ["<s>plain"])
    assert not adds_special_tokens(_CountingTokenizer(chat_template="{{ bos_token }}<s>"), ["plain"])
    assert adds_special_tokens(_CountingTokenizer(bos_token=None), ["<s>plain"])
    assert adds_special_tokens(_CountingTokenizer(chat_template=None), [])
    # Without BOS in the text the tokenizer adds it, so an exact fit of content alone is one over.
    assert count_overlong(token_lengths(_CountingTokenizer(), [" ".join(["w"] * 8)]), 8) == 1


def test_a_processor_counts_through_its_inner_text_tokenizer_without_padding():
    processor = _PaddingProcessor(_CountingTokenizer())

    # The processor's own call would pad the short row to four tokens.
    assert list(token_lengths(processor, ["a", "a b c"])) == [2, 4]
    assert count_overlong(token_lengths(processor, ["a", "a b c"]), 2) == 1


def test_special_tokens_read_the_processor_first_then_its_tokenizer():
    # No BOS or template on the processor: the inner tokenizer's are read, as unsloth_zoo does.
    assert not adds_special_tokens(_PaddingProcessor(_CountingTokenizer(chat_template="<s>{{ x }}")), ["plain"])
    assert adds_special_tokens(_PaddingProcessor(_CountingTokenizer()), ["plain"])
    # A processor's own template wins over the inner one.
    assert adds_special_tokens(
        _PaddingProcessor(_CountingTokenizer(chat_template=_BOS), bos_token=_BOS, chat_template="{{ x }}"), ["plain"]
    )


def test_the_overlong_error_counts_the_rows_and_says_they_would_be_truncated_or_dropped():
    assert overlong_problem(iter([10, 2048]), 2048) is None

    problem = overlong_problem(iter([10, 2049, 4000]), 2048)

    assert (problem or "").startswith("2 of 3 samples are longer than"), problem
    assert all(word in (problem or "") for word in ("2048 tokens", "truncate", "drop")), problem


def test_dataset_lengths_are_checked_as_the_trainer_tokenizes_and_raise_a_dataset_error():
    tokenizer = _CountingTokenizer()

    # The rows carry BOS, so no second one is counted: three tokens fit a window of three.
    check_dataset_lengths(tokenizer, ["<s> a b", "<s> c"], 3)
    try:
        check_dataset_lengths(tokenizer, ["<s> a b", "<s> a b c d"], 3)
    except DatasetError as error:
        assert str(error).startswith("1 of 2 samples are longer than the maximum sequence length of 3"), error
        return
    raise AssertionError("an over-long row was accepted")


def _render_everything(messages, tools):
    return json.dumps({"tools": tools, "messages": messages})


def test_a_template_rendering_calls_and_offers_passes_the_probe():
    assert tool_template_problem(_render_everything) is None


def test_a_template_dropping_tool_calls_fails_the_probe():
    def offers_only(messages, tools):
        return json.dumps({"tools": tools, "messages": [m.get("content") for m in messages]})

    problem = tool_template_problem(offers_only)
    assert "drops tool calls" in (problem or ""), problem


def test_a_template_rendering_only_the_historical_call_fails_the_probe():
    def calls_only(messages, _tools):
        return json.dumps(messages)

    problem = tool_template_problem(calls_only)
    assert "drops the offered tool declarations" in (problem or ""), problem


def test_a_template_declaring_tools_only_on_a_generation_prompt_fails_the_probe():
    def offer_before_generation(messages, tools):
        offer = tools if messages[-1]["role"] == "user" else None
        return json.dumps({"tools": offer, "messages": messages})

    problem = tool_template_problem(offer_before_generation)
    assert "drops the offered tool declarations" in (problem or ""), problem


def test_the_probe_renders_a_training_shaped_transcript():
    seen = []

    def recording(messages, tools):
        seen.append(messages)
        return _render_everything(messages, tools)

    assert tool_template_problem(recording) is None

    assert len(seen) == 1, seen
    assert [message["role"] for message in seen[0]] == ["system", "user", "assistant", "tool", "assistant"], seen
    assert isinstance(seen[0][2]["tool_calls"][0]["function"]["arguments"], dict), seen


_DEFAULT_TEMPLATE = "<|im_start|>{role}\n{content}<|im_end|>\n"
_TOOL_USE_TEMPLATE = "<turn role={role}>{content}</turn>"


def _named_template_render(messages, tools):
    """transformers' dict-template choice: the ``tool_use`` entry only when tools are passed."""
    template = _TOOL_USE_TEMPLATE if tools is not None else _DEFAULT_TEMPLATE
    return "".join(template.format(role=message["role"], content=message["content"]) for message in messages)


def test_delimiters_come_from_the_template_the_tool_rows_render_with():
    tools = [{"type": "function", "function": {"name": "f", "description": "", "parameters": {"type": "object"}}}]

    assert turn_delimiters(_named_template_render, tools) == ("<turn role=user>", "<turn role=assistant>")
    assert turn_delimiters(_named_template_render, None) == ("<|im_start|>user\n", "<|im_start|>assistant\n")


def test_delimiters_skip_a_tool_block_written_into_the_first_user_turn():
    def tools_in_first_user_turn(messages, tools):
        rendered, first = "", True
        for message in messages:
            content = message["content"]
            if message["role"] == "user" and first and tools:
                content = "Given the user these functions: " + json.dumps(tools) + "\n\n" + content
                first = False
            rendered += f"<|start_header_id|>{message['role']}<|end_header_id|>\n\n{content}<|eot_id|>"
        return rendered

    tools = [{"type": "function", "function": {"name": "f", "description": "", "parameters": {"type": "object"}}}]

    assert turn_delimiters(tools_in_first_user_turn, tools) == (
        "<|start_header_id|>user<|end_header_id|>\n\n",
        "<|start_header_id|>assistant<|end_header_id|>\n\n",
    )
    assert turn_delimiters(lambda _messages, _tools: "plain text", tools) is None


def _qwen_think_render(messages, tools):
    """Qwen3.5's template shape: the offer merged into the system turn, ``<tool_call>`` blocks after the content, tool
    results as user ``<tool_response>`` turns, and a ``<think>`` block, empty without reasoning, on every assistant turn
    after the last real user turn.

    Inline reasoning in the content is split out the way the real template splits it; earlier turns drop it.
    """
    system = messages[0]["content"] if messages[0]["role"] == "system" else ""
    if tools:
        system = "# Tools " + json.dumps(tools) + ("\n\n" + system if system else "")
    rendered = f"<|im_start|>system\n{system}<|im_end|>\n" if system else ""
    last_user = max(index for index, message in enumerate(messages) if message["role"] == "user")
    for index, message in enumerate(messages):
        role, content = message["role"], message.get("content") or ""
        if role == "user":
            rendered += f"<|im_start|>user\n{content}<|im_end|>\n"
        elif role == "tool":
            rendered += f"<|im_start|>user\n<tool_response>\n{content}\n</tool_response><|im_end|>\n"
        elif role == "assistant":
            reasoning = ""
            if "</think>" in content:
                reasoning = content.split("</think>")[0].split("<think>")[-1].strip("\n")
                content = content.split("</think>")[-1].lstrip("\n")
            think = f"<think>\n{reasoning}\n</think>\n\n" if index > last_user else ""
            calls = "\n".join(
                f"<tool_call>\n<function={call['function']['name']}>\n"
                + "".join(f"<parameter={k}>\n{v}\n</parameter>\n" for k, v in call["function"]["arguments"].items())
                + "</function>\n</tool_call>"
                for call in message.get("tool_calls") or []
            )
            separator = "\n\n" if content and calls else ""
            rendered += f"<|im_start|>assistant\n{think}{content}{separator}{calls}<|im_end|>\n"
    return rendered


def _harmony_render(messages, tools):
    """gpt-oss's harmony shape: answers on the final channel, each tool call under its own ``to=functions.x`` header."""
    rendered = "<|start|>system<|message|>Reasoning: medium<|end|>"
    system = messages[0]["content"] if messages[0]["role"] == "system" else ""
    if tools or system:
        rendered += f"<|start|>developer<|message|>{system}\n# Tools {json.dumps(tools)}<|end|>"
    for message in messages:
        role, content = message["role"], message.get("content") or ""
        if role == "user":
            rendered += f"<|start|>user<|message|>{content}<|end|>"
        elif role == "tool":
            rendered += f"<|start|>functions to=assistant<|channel|>commentary<|message|>{content}<|end|>"
        elif message.get("tool_calls"):
            call = message["tool_calls"][0]["function"]
            rendered += (
                f"<|start|>assistant to=functions.{call['name']}<|channel|>commentary json<|message|>"
                f"{json.dumps(call['arguments'])}<|call|>"
            )
        elif role == "assistant":
            rendered += f"<|start|>assistant<|channel|>final<|message|>{content}<|end|>"
    return rendered


def _supervised(rendered, delimiters, mask_out=""):
    """Per character, whether unsloth_zoo's masking keeps it: from each response delimiter up to the next message
    opener (the special prefix both delimiters share), with each ``mask_out`` occurrence re-masked."""
    instruction, response = delimiters
    opener = "".join(
        a for a, _ in itertools.takewhile(lambda pair: pair[0] == pair[1], zip(instruction, response, strict=False))
    )
    kept, start = [False] * len(rendered), rendered.find(response)
    while start >= 0:
        begin = start + len(response)
        end = rendered.find(opener, begin)
        end = end if end >= 0 else len(rendered)
        kept[begin:end] = [True] * (end - begin)
        start = rendered.find(response, begin)
    at = rendered.find(mask_out) if mask_out else -1
    while at >= 0:
        kept[at : at + len(mask_out)] = [False] * len(mask_out)
        at = rendered.find(mask_out, at + 1)
    return kept


def _supervised_text(rendered, delimiters, mask_out=""):
    """The text the masking keeps (``_supervised``)."""
    return "".join(c for c, keep in zip(rendered, _supervised(rendered, delimiters, mask_out), strict=True) if keep)


class _CharProcessor:
    """Renders through a fake template and tokenizes one id per character, so supervised ids decode back exactly."""

    bos_token = None
    chat_template = ""

    def __init__(self, render_messages):
        self._render = render_messages

    def apply_chat_template(
        self, messages, chat_template=None, tools=None, tokenize=False, add_generation_prompt=False
    ):
        return self._render(messages, tools)

    def __call__(self, text, add_special_tokens=True, padding=False):
        return {"input_ids": [[ord(character) for character in row] for row in text]}

    def decode(self, ids):
        return "".join(map(chr, ids))


def _char_mask(delimiters, mask_out=""):
    """The trainer's labelling function in the shape unsloth_zoo returns it, over ``_CharProcessor`` ids."""

    def mask(examples):
        labels = []
        for ids in examples["input_ids"]:
            kept = _supervised("".join(map(chr, ids)), delimiters, mask_out)
            labels.append([token if keep else -100 for token, keep in zip(ids, kept, strict=True)])
        return {"labels": labels}

    return mask


def _probe_supervision(render_messages):
    """Delimiters, scaffold and masking derived from ``render_messages`` as train.py derives them, then the check."""
    tools = [{"type": "function", "function": {"name": "f", "description": "", "parameters": {"type": "object"}}}]
    delimiters = turn_delimiters(render_messages, tools)
    assert delimiters is not None
    scaffold = empty_reasoning_scaffold(render_messages, tools, delimiters[1])
    return tool_call_supervision_problem(_CharProcessor(render_messages), _char_mask(delimiters, scaffold))


def test_a_tool_call_inside_the_supervised_assistant_turn_passes_the_supervision_probe():
    assert _probe_supervision(_qwen_think_render) is None


def test_a_tool_call_under_its_own_header_fails_the_supervision_probe():
    # The render probe alone passes: the call and the offer are both in the text.
    assert tool_template_problem(_harmony_render) is None
    assert turn_delimiters(_harmony_render, []) == (
        "<|start|>user<|message|>",
        "<|start|>assistant<|channel|>final<|message|>",
    )

    problem = _probe_supervision(_harmony_render)

    assert (problem or "").startswith("The loss masking read from the base model's chat template does not train"), (
        problem
    )
    assert "Choose a base checkpoint whose template supports tool use." in (problem or ""), problem


def test_the_empty_think_scaffold_is_masked_while_real_reasoning_stays_supervised():
    tools = [{"type": "function", "function": {"name": "f", "description": "", "parameters": {"type": "object"}}}]
    delimiters = turn_delimiters(_qwen_think_render, tools)
    assert delimiters is not None
    scaffold = empty_reasoning_scaffold(_qwen_think_render, tools, delimiters[1])

    assert scaffold == "<think>\n\n</think>\n\n", scaffold
    plain = dict(SAMPLE, parts=[SAMPLE["parts"][0], {"kind": "text", "sequence": 1, "content": "Here is the readme."}])
    kept = _supervised_text(_qwen_think_render(to_messages(plain), tools), delimiters, scaffold)
    assert "Here is the readme." in kept, kept
    assert "<think>" not in kept, kept
    # Two assistant turns after the last user turn (tool call, answer): both scaffolds go, the call stays supervised.
    rendered = _qwen_think_render(to_messages(SAMPLE), tools)
    assert rendered.count(scaffold) == 2, rendered
    kept = _supervised_text(rendered, delimiters, scaffold)
    assert "Here is the readme." in kept, kept
    assert "<think>" not in kept, kept
    assert "<tool_call>\n<function=read_file>\n<parameter=path>\nREADME.md\n</parameter>" in kept, kept
    assert "# Title" not in kept, kept
    reasoned = dict(
        plain, parts=[SAMPLE["parts"][0], {"kind": "text", "sequence": 1, "content": "<think>\nWhy.\n</think>\n\nSo."}]
    )
    kept = _supervised_text(_qwen_think_render(to_messages(reasoned), tools), delimiters, scaffold)
    assert kept.startswith("<think>\nWhy.\n</think>\n\nSo."), kept


def test_a_template_without_a_think_block_has_no_scaffold():
    assert empty_reasoning_scaffold(_named_template_render, None, "<|im_start|>assistant\n") == ""
    assert empty_reasoning_scaffold(lambda _messages, _tools: "plain text", None, "<|im_start|>assistant\n") == ""


def test_answers_with_and_without_reasoning_stay_supervised_on_a_qwen_think_template():
    tools = [{"type": "function", "function": {"name": "f", "description": "", "parameters": {"type": "object"}}}]
    delimiters = turn_delimiters(_qwen_think_render, tools)

    # The shared header only: an empty think block in the marker would never match a turn that has reasoning.
    assert delimiters == ("<|im_start|>user\n", "<|im_start|>assistant\n"), delimiters
    for answer in ("<think>\nThe user wants the readme.\n</think>\n\nHere is the readme.", "Here is the readme."):
        row = dict(SAMPLE, parts=[SAMPLE["parts"][0], {"kind": "text", "sequence": 1, "content": answer}])
        rendered = _qwen_think_render(to_messages(row), tools)
        assert "Here is the readme." in _supervised_text(rendered, delimiters), (answer, rendered)
    # A multi-turn row: the earlier answer has no think block and is supervised as well.
    two_turns = dict(
        SAMPLE,
        parts=[
            {"kind": "user", "sequence": 0, "content": "hi"},
            {"kind": "text", "sequence": 1, "content": "Earlier answer."},
            {"kind": "user", "sequence": 2, "content": "and now?"},
            {"kind": "text", "sequence": 3, "content": "<think>\nr\n</think>\n\nLater answer."},
        ],
    )
    kept = _supervised_text(_qwen_think_render(to_messages(two_turns), tools), delimiters)
    assert "Earlier answer." in kept, kept
    assert "Later answer." in kept, kept
    assert "and now?" not in kept, kept


def test_a_shared_header_cut_short_of_the_role_is_refused():
    def different_headers(messages, _tools):
        last_user = max(index for index, message in enumerate(messages) if message["role"] == "user")
        return "".join(
            f"<|{'late' if index > last_user else 'early'}_{message['role']}|>{message['content']}"
            for index, message in enumerate(messages)
        )

    # The two assistant headers share only "<|"; that would match every turn, so no delimiters are better.
    assert turn_delimiters(different_headers, None) is None


class _NamedTemplateProcessor:
    """The pinned ``ProcessorMixin.apply_chat_template`` choice: ``default`` unless a template name is passed."""

    def __init__(self):
        self.chat_template = {"default": "default", "tool_use": "tool_use"}
        self.calls = []

    def apply_chat_template(
        self, messages, chat_template=None, tools=None, tokenize=False, add_generation_prompt=False
    ):
        self.calls.append((chat_template, tools, tokenize, add_generation_prompt))
        chosen = (
            self.chat_template[chat_template] if chat_template in self.chat_template else self.chat_template["default"]
        )
        return f"[{chosen}]" + json.dumps({"tools": tools, "messages": messages})


def test_a_processor_renders_tool_rows_with_its_tool_use_template():
    processor = _NamedTemplateProcessor()
    tools = [{"type": "function", "function": {"name": "f", "description": "", "parameters": {"type": "object"}}}]
    messages = [{"role": "user", "content": "u"}]

    assert render(processor, messages, tools).startswith("[tool_use]")
    # No tools offered, or an empty offer: the default template, as llama-server picks it.
    assert render(processor, messages, None).startswith("[default]")
    assert render(processor, messages, []).startswith("[default]")
    assert processor.calls[-1] == (None, None, False, False), processor.calls
    # A named-template dict without a tool_use entry keeps its default.
    processor.chat_template = {"default": "default"}
    assert render(processor, messages, tools).startswith("[default]")
    # The probe and the delimiters render through the same choice.
    processor.chat_template = {"default": "default", "tool_use": "tool_use"}
    processor.calls.clear()
    tool_template_problem(lambda m, t: render(processor, m, t))
    turn_delimiters(lambda m, t: render(processor, m, t), tools)
    assert [call[0] for call in processor.calls] == ["tool_use", "tool_use"], processor.calls


def test_a_template_that_raises_fails_the_probe():
    def raises(_messages, _tools):
        raise RuntimeError("no tool branch")

    assert tool_template_problem(raises) == "The base model's chat template cannot render tool calls: no tool branch"


class _Emits:
    def __init__(self):
        self.events = []

    def __call__(self, event, **fields):
        self.events.append((event, fields))

    def heartbeats(self):
        return sum(1 for event, _ in self.events if event == "heartbeat")


def _fake_clock(ticks, on_tick=None):
    """A wait that lets ``ticks`` intervals pass, calling ``on_tick(n)`` before each, then reports stop."""
    elapsed = []

    def wait(interval):
        if len(elapsed) == ticks:
            return True
        elapsed.append(interval)
        if on_tick:
            on_tick(len(elapsed))
        return False

    return wait


def test_heartbeat_beats_until_armed_then_stays_silent():
    emits = _Emits()
    heartbeat = Heartbeat(emits, interval=20, wait=_fake_clock(5, lambda tick: tick == 3 and heartbeat.arm()))

    heartbeat.run()

    # Ticks 1 and 2 beat; the loop arms during tick 3, so ticks 3 to 5 are silent.
    assert emits.events == [("heartbeat", {"phase": "loading"})] * 2, emits.events


def test_a_phase_change_disarms_the_heartbeat_for_a_silent_save():
    emits = _Emits()
    heartbeat = Heartbeat(emits, interval=20, wait=_fake_clock(2))
    heartbeat.phase("training")
    heartbeat.arm()
    heartbeat.phase("saving")

    heartbeat.run()

    assert emits.events[-2:] == [("heartbeat", {"phase": "saving"})] * 2, emits.events


def test_a_first_step_that_never_completes_goes_silent():
    emits = _Emits()
    heartbeat = Heartbeat(
        emits, wait=_fake_clock(6, lambda tick: tick == 3 and callback.on_step_begin(None, None, None))
    )
    heartbeat.phase("training")
    callback = StepLiveness(heartbeat)

    heartbeat.run()

    # Two beats before the first step begins; then four intervals pass with no step completing and nothing is emitted,
    # so the host's inactivity watchdog sees the stall.
    assert emits.heartbeats() == 2, emits.events
    assert emits.events[-1] == ("heartbeat", {"phase": "training"}), emits.events


def test_single_step_starts_at_the_configured_learning_rate_and_longer_schedules_are_unchanged():
    class Config:
        warmup_steps = 0.03

        def get_warmup_steps(self, num_training_steps):
            return math.ceil(self.warmup_steps * num_training_steps)

    modules = {"unsloth": types.ModuleType("unsloth"), "trl": types.SimpleNamespace(SFTConfig=Config)}
    with mock.patch.dict(sys.modules, modules):
        sys.modules.pop("train", None)
        import train

    config = train.TrainingConfig()
    assert config.get_warmup_steps(1) == 0
    assert config.get_warmup_steps(2) == 1
    assert config.get_warmup_steps(100) == 3
    config.warmup_steps = 0
    assert config.get_warmup_steps(1) == 0
    assert config.get_warmup_steps(2) == 0


def test_the_trainer_speaks_job_contract_two():
    # Pinned literally: the C# side writes TrainingJobConfigV1.CurrentContractVersion, asserted as 2 there.
    assert CONTRACT_VERSION == 2


def _silent_heartbeat(emits):
    """A heartbeat in the training phase; its thread loop runs after the steps, so it must stay silent once armed."""
    heartbeat = Heartbeat(emits, wait=_fake_clock(3))
    heartbeat.phase("training")
    return heartbeat


def test_every_optimizer_step_beats_with_gradient_accumulation_one():
    emits = _Emits()
    heartbeat = _silent_heartbeat(emits)
    callback = StepLiveness(heartbeat)

    # transformers with gradient_accumulation_steps=1: no substep event, one step_end per update.
    for _ in range(4):
        callback.on_step_begin(None, None, None)
        callback.on_step_end(None, None, None)
    heartbeat.run()

    assert emits.heartbeats() == 4, emits.events


def test_every_micro_batch_beats_with_gradient_accumulation_above_one():
    emits = _Emits()
    heartbeat = _silent_heartbeat(emits)
    callback = StepLiveness(heartbeat)

    # gradient_accumulation_steps=4: substep_end after the three non-final micro-batches, step_end after the update.
    for _ in range(2):
        callback.on_step_begin(None, None, None)
        for _ in range(3):
            callback.on_substep_end(None, None, None)
        callback.on_step_end(None, None, None)
    heartbeat.run()

    assert emits.heartbeats() == 8, emits.events
    assert all(fields == {"phase": "training"} for event, fields in emits.events if event == "heartbeat")


class _Stdout:
    def __init__(self):
        self.writes = []
        self.flushes = 0

    def write(self, text):
        self.writes.append(text)
        return len(text)

    def flush(self):
        self.flushes += 1


def test_emit_writes_each_event_as_one_whole_line():
    stdout = _Stdout()
    with contextlib.redirect_stdout(stdout):
        emit("progress", step=1, loss=0.5)
        emit("heartbeat", phase="training")

    assert len(stdout.writes) == 2, stdout.writes
    assert all(write.endswith("\n") and write.count("\n") == 1 for write in stdout.writes), stdout.writes
    assert json.loads(stdout.writes[0]) == {"event": "progress", "step": 1, "loss": 0.5}
    assert stdout.flushes == 2


def test_delimiters_are_read_back_from_each_family_template():
    chatml = "<|im_start|>system\nS<|im_end|>\n<|im_start|>user\nU<|im_end|>\n<|im_start|>assistant\nA<|im_end|>\n"
    llama = (
        "<|begin_of_text|><|start_header_id|>user<|end_header_id|>\n\nU<|eot_id|>"
        "<|start_header_id|>assistant<|end_header_id|>\n\nA<|eot_id|>"
    )
    gemma = "<bos><start_of_turn>user\nU<end_of_turn>\n<start_of_turn>model\nA<end_of_turn>\n"

    assert delimiter_before(chatml, "U", ("user",)) == "<|im_start|>user\n"
    assert delimiter_before(chatml, "A", ("assistant", "model")) == "<|im_start|>assistant\n"
    assert delimiter_before(llama, "U", ("user",)) == "<|start_header_id|>user<|end_header_id|>\n\n"
    assert delimiter_before(llama, "A", ("assistant", "model")) == "<|start_header_id|>assistant<|end_header_id|>\n\n"
    assert delimiter_before(gemma, "U", ("user",)) == "<start_of_turn>user\n"
    assert delimiter_before(gemma, "A", ("assistant", "model")) == "<start_of_turn>model\n"
    # A template with no recognisable turn marker must report absence rather than guess.
    assert delimiter_before("plain text", "U", ("user",)) is None


class _Tokenizer:
    """The only part of a tokenizer this guard reads. Importing transformers here would need the 7 GB runtime venv."""

    def __init__(self, chat_template=None):
        if chat_template is not None:
            self.chat_template = chat_template


def _is_rejected(tokenizer, source_dir=None):
    try:
        assert_safe_chat_template_names(tokenizer, source_dir)
    except ValueError:
        return True
    return False


def test_ordinary_chat_templates_are_accepted():
    # A plain string template has no names to write out at all, and a tokenizer may carry no template.
    assert not _is_rejected(_Tokenizer("{{ messages }}"))
    assert not _is_rejected(_Tokenizer())
    assert not _is_rejected(_Tokenizer({"default": "a", "tool_use": "b", "rag.v2": "c"}))


def test_path_traversing_chat_template_names_are_rejected():
    for name in ("../../evil", "sub/evil", "sub\\evil", "/etc/cron.d/evil", ".", "..", "", "ev\x00il"):
        assert _is_rejected(_Tokenizer({"default": "a", name: "attacker content"})), name


def test_unsafe_additional_chat_template_files_are_rejected():
    with tempfile.TemporaryDirectory() as source_dir:
        templates = os.path.join(source_dir, "additional_chat_templates")
        os.mkdir(templates)
        with open(os.path.join(templates, "tool_use.jinja"), "w", encoding="utf-8") as handle:
            handle.write("a")

        assert not _is_rejected(_Tokenizer(), source_dir)

        # Loaded as a template named after its stem, so a stem that is not a plain filename is the same escape.
        # A literal backslash is the traversal a POSIX filesystem will actually accept in a filename.
        with open(os.path.join(templates, "..\\..\\evil.jinja"), "w", encoding="utf-8") as handle:
            handle.write("attacker content")

        assert _is_rejected(_Tokenizer(), source_dir)


def _load_error(*lines):
    """The DatasetError message load_samples raises for a JSONL file made of ``lines``, or None when it loads."""
    with tempfile.TemporaryDirectory() as directory:
        path = os.path.join(directory, "dataset.jsonl")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")
        try:
            load_samples(path, None)
        except DatasetError as error:
            return str(error)
    return None


def test_malformed_dataset_lines_are_dataset_errors_naming_the_line():
    good = json.dumps(SAMPLE)
    assert _load_error(good) is None
    assert _load_error(good, '{"truncated": ') == "line 2 is not valid JSON (Expecting value)."
    assert _load_error(good, "", "[1, 2]") == "line 3 is not a JSON object."
    assert _load_error(json.dumps({**SAMPLE, "parts": {"kind": "user"}})) == (
        "line 1 has a 'parts' value that is not a list of objects."
    )
    assert _load_error(json.dumps({**SAMPLE, "parts": ["text"]})) == (
        "line 1 has a 'parts' value that is not a list of objects."
    )


def main():
    for name, case in sorted(globals().items()):
        if name.startswith("test_") and callable(case):
            case()
            print(f"ok {name}")
    print(json.dumps({"passed": True}))


if __name__ == "__main__":
    main()
