"""Self-checks for the pure-python exporter helpers. Run: ``python3 tools/training/test_exportlib.py``.

Deliberately assert-based with no framework, for the same reason as test_trainlib.py: this file has to run inside
the sandboxed training venv, which pins exactly the packages the trainer needs and nothing else.
"""

import json
import os
import tempfile
from pathlib import Path

from exportlib import (
    CONTRACT_VERSION,
    MERGED_DIRECTORY_NAME,
    ExportConfigError,
    merged_directory,
    protocol_line,
    validate_config,
)

JOB = {
    "contractVersion": CONTRACT_VERSION,
    "mode": "merge",
    "basePath": "/data/training/base/checkpoint",
    "adapterDir": "/data/training/runs/r1/staged",
    "outputDir": "/data/training/runs/r1/staged",
}


def _local_job(root):
    base = Path(root) / "base"
    adapter = Path(root) / "adapter"
    base.mkdir()
    adapter.mkdir()
    (adapter / "adapter_config.json").write_text(json.dumps({"base_model_name_or_path": str(base)}), encoding="utf-8")
    job = dict(JOB, basePath=str(base), adapterDir=str(adapter), outputDir=root)
    return job, base, adapter


def test_validate_returns_absolute_paths_and_the_merged_subdirectory():
    with tempfile.TemporaryDirectory() as root:
        job, expected_base, expected_adapter = _local_job(root)
        base, adapter, merged = validate_config(job)

        assert base == str(expected_base)
        assert adapter == str(expected_adapter)
        assert merged == os.path.join(root, MERGED_DIRECTORY_NAME)


def test_validate_makes_a_relative_path_absolute():
    with tempfile.TemporaryDirectory() as root:
        job, _, expected_adapter = _local_job(root)
        _, adapter, _ = validate_config(dict(job, adapterDir=os.path.relpath(expected_adapter)))

        assert os.path.isabs(adapter)
        assert adapter == str(expected_adapter)


def test_validate_rejects_a_different_or_missing_base_before_merging():
    with tempfile.TemporaryDirectory() as root:
        job, base, _ = _local_job(root)
        other = Path(root) / "other"
        other.mkdir()
        _expect_error(dict(job, basePath=str(other)), "base checkpoint")
        _expect_error(dict(job, basePath=str(other / "missing")), "base checkpoint")
        base.rmdir()
        _expect_error(job, "base checkpoint")


def test_validate_rejects_missing_malformed_or_relative_adapter_identity_without_disclosing_paths():
    with tempfile.TemporaryDirectory() as root:
        job, base, adapter = _local_job(root)
        config = adapter / "adapter_config.json"
        config.unlink()
        _expect_error(job, "base checkpoint")
        relative = json.dumps({"base_model_name_or_path": os.path.relpath(base)})
        for value in ("{", "[]", "{}", '{"base_model_name_or_path":13}', relative):
            config.write_text(value, encoding="utf-8")
            _expect_error(job, "base checkpoint")


def test_validate_rejects_a_foreign_contract_version():
    _expect_error(dict(JOB, contractVersion=CONTRACT_VERSION + 1), "contract version")


def test_validate_rejects_the_adapter_mode():
    # The adapter export runs convert_lora_to_gguf.py on the host and never reaches this script; asking for it here
    # is a configuration mistake, not a supported path.
    _expect_error(dict(JOB, mode="adapter"), "Unsupported export mode")


def test_validate_rejects_a_missing_or_blank_path():
    for key in ("basePath", "adapterDir", "outputDir"):
        _expect_error({item: value for item, value in JOB.items() if item != key}, key)
        _expect_error(dict(JOB, **{key: "   "}), key)


def test_validate_rejects_a_non_object_configuration():
    _expect_error([], "not an object")


def test_merged_directory_is_a_fixed_child_of_the_output_directory():
    assert merged_directory("/x") == os.path.join("/x", MERGED_DIRECTORY_NAME)


def test_protocol_line_is_one_json_object_with_the_event_first():
    line = protocol_line("artifact", kind="MergedHfDir", path="/x/merged-hf")

    assert "\n" not in line
    parsed = json.loads(line)
    assert parsed == {"event": "artifact", "kind": "MergedHfDir", "path": "/x/merged-hf"}
    assert next(iter(parsed)) == "event"


def _expect_error(config, fragment):
    try:
        validate_config(config)
    except ExportConfigError as error:
        assert fragment in str(error), f"expected '{fragment}' in '{error}'"
        if fragment == "base checkpoint":
            assert os.path.dirname(config["basePath"]) not in str(error)
            assert config["adapterDir"] not in str(error)
        return
    raise AssertionError(f"expected an ExportConfigError mentioning '{fragment}'")


def main():
    for name, case in sorted(globals().items()):
        if name.startswith("test_") and callable(case):
            case()
            print(f"ok {name}")
    print(json.dumps({"passed": True}))


if __name__ == "__main__":
    main()
