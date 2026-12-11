#!/usr/bin/env python3
from __future__ import annotations

import re
import shutil
import subprocess
import tempfile
import textwrap
import unittest
from collections.abc import Callable
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = REPO_ROOT / ".github" / "workflows" / "release.yml"
PACKAGE_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "package-velopack.yml"
DEV_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "dev-build.yml"
PACKAGE_VERSIONS = REPO_ROOT / "Directory.Packages.props"
BUILD_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "build-and-test.yml"
WINDOWS_WORKFLOW = REPO_ROOT / ".github" / "workflows" / "windows-tests.yml"
VERSION_READER = REPO_ROOT / "scripts" / "read-release-version.py"
PACKAGE_RC = REPO_ROOT / "publish" / "package-rc.sh"
PACKAGE_TESTER_WIN = REPO_ROOT / "publish" / "package-tester-win.ps1"


def write_shipped_payload(publish_dir: Path) -> None:
    """The training runtime as a real payload carries it, plus a benchmark corpus file whose name looks like a test."""
    scripts = publish_dir / "training-scripts"
    scripts.mkdir()
    (scripts / "train.py").write_text("shipped", encoding="utf-8")
    (scripts / "modellab.py").write_text("shipped", encoding="utf-8")
    corpus = publish_dir / "benchmark-corpus"
    corpus.mkdir()
    (corpus / "test_corpus.py").write_text("shipped data", encoding="utf-8")


def assert_training_payload_guard(
    case: unittest.TestCase, run_guard: Callable[[Path], subprocess.CompletedProcess[str]]
) -> None:
    """A packager guard refuses a training test module at any depth and a missing train.py, and passes the rest."""
    for planted in ("training-scripts/test_x.py", "training-scripts/sub/test_x.py"):
        with case.subTest(planted=planted), tempfile.TemporaryDirectory() as root:
            publish_dir = Path(root)
            write_shipped_payload(publish_dir)
            clean = run_guard(publish_dir)
            case.assertEqual(0, clean.returncode, clean.stderr)
            planted_file = publish_dir / planted
            planted_file.parent.mkdir(parents=True, exist_ok=True)
            planted_file.write_text("test", encoding="utf-8")
            leaked = run_guard(publish_dir)
            case.assertNotEqual(0, leaked.returncode, leaked.stdout)
            case.assertIn("Python test module", leaked.stderr + leaked.stdout)
    with case.subTest(missing="training-scripts/train.py"), tempfile.TemporaryDirectory() as root:
        publish_dir = Path(root)
        write_shipped_payload(publish_dir)
        (publish_dir / "training-scripts" / "train.py").unlink()
        missing = run_guard(publish_dir)
        case.assertNotEqual(0, missing.returncode, missing.stdout)
        case.assertIn("train.py is missing", missing.stderr + missing.stdout)


class ReleaseWorkflowContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.source = WORKFLOW.read_text(encoding="utf-8")
        cls.package_source = PACKAGE_WORKFLOW.read_text(encoding="utf-8")
        cls.dev_source = DEV_WORKFLOW.read_text(encoding="utf-8")
        cls.package_versions = PACKAGE_VERSIONS.read_text(encoding="utf-8")
        # release.yml plus the packaging workflow it calls: the surface a tag release renders.
        cls.packaging = cls.source + "\n" + cls.package_source
        cls.build_source = BUILD_WORKFLOW.read_text(encoding="utf-8")
        cls.version_reader = VERSION_READER.read_text(encoding="utf-8")

    def test_release_identity_comes_from_single_manifest(self) -> None:
        self.assertNotRegex(self.source, r"grep.+Directory\.Build\.props")
        self.assertIn("scripts/read-release-version.py", self.source)
        self.assertIn('Path("eng/ReleaseVersion.props")', self.version_reader)

    def test_frontend_license_gate_installs_sdk_runtime_and_pinned_dotnet_tools(self) -> None:
        client_job = re.search(r"\n  client-react:\n(?P<body>.*)", self.build_source, re.DOTALL)
        self.assertIsNotNone(client_job)
        body = client_job.group("body")
        license_gate = body.index("name: Check dependency licenses")
        for prerequisite in (
            "dotnet-version: 8.0.x",
            "global-json-file: global.json",
            "dotnet tool restore --tool-manifest ../dotnet-tools.json",
        ):
            self.assertIn(prerequisite, body)
            self.assertLess(body.index(prerequisite), license_gate)

    def test_frontend_ci_uses_the_shared_acceptance_gate(self) -> None:
        client_job = re.search(r"\n  client-react:\n(?P<body>.*)", self.build_source, re.DOTALL)
        self.assertIsNotNone(client_job)
        body = client_job.group("body")
        self.assertEqual(1, body.count("run: pnpm run acceptance"))
        self.assertNotIn("run: pnpm run build", body)
        self.assertNotIn("run: pnpm run validate", body)

    def test_cross_platform_release_job_pins_python_and_uses_python_command(self) -> None:
        build_job = re.search(r"\n  build-pack:\n(?P<body>.*)", self.package_source, re.DOTALL)
        self.assertIsNotNone(build_job)
        body = build_job.group("body")
        setup = "uses: actions/setup-python@6d4fd22b20465ccc0f7354476588e8df7c9ca0e0 # v7.1.0"
        self.assertIn(setup, body)
        self.assertIn("python-version: '3.14'", body)
        self.assertNotIn("python3", body)
        self.assertIn("python scripts/compliance/create_bundle_input_manifest.py", body)

    def test_every_linux_job_running_repo_python_pins_python_first(self) -> None:
        """scripts/** targets Python 3.13 and run-release-contract-tests.sh refuses an older python3; an Ubuntu 24.04
        runner image ships 3.12, so each job provisions the pinned interpreter before its first Python use."""
        setup = (
            "uses: actions/setup-python@6d4fd22b20465ccc0f7354476588e8df7c9ca0e0 # v7.1.0\n"
            "        with:\n"
            "          python-version: '3.14'"
        )
        uses_python = re.compile(r"python3? |\.py\b|run-release-contract-tests\.sh|openapi:breaking")
        checked = []
        for name, source in (("build-and-test.yml", self.build_source), ("release.yml", self.source)):
            jobs = source[source.index("\njobs:\n") :]
            for job in re.finditer(r"\n  (?P<name>[a-z-]+):\n(?P<body>.*?)(?=\n  [a-z-]+:\n|\Z)", jobs, re.DOTALL):
                body = "\n".join(line for line in job["body"].splitlines() if not line.lstrip().startswith("#"))
                first = uses_python.search(body)
                if "runs-on: ubuntu" not in body or first is None:
                    continue
                checked.append(f"{name}:{job['name']}")
                with self.subTest(job=checked[-1]):
                    self.assertIn(setup, body)
                    self.assertLess(body.index(setup), first.start())
        for job in ("release-contracts", "python-quality"):
            self.assertIn(f"build-and-test.yml:{job}", checked)

    def test_release_serialization_is_repository_wide(self) -> None:
        self.assertIn("group: official-release-${{ github.repository }}", self.source)
        self.assertNotIn("group: release-${{ github.ref }}", self.source)

    def test_windows_is_portable_only_and_linux_is_appimage(self) -> None:
        self.assertIn('pack-args: "--noInst"', self.package_source)
        self.assertIn('--runtime "${{ matrix.rid }}"', self.package_source)
        self.assertNotIn("--noPortable", self.package_source)
        self.assertRegex(self.package_source, r"icon-args: .+\.png")

    def test_windows_publishes_csharp_launcher_for_framework_dependent_payload(self) -> None:
        build_job = re.search(r"\n  build-pack:\n(?P<body>.*)", self.package_source, re.DOTALL)
        self.assertIsNotNone(build_job)
        body = build_job.group("body")
        publish = body.index("name: Publish (${{ matrix.rid }})")
        launcher = body.index("name: Build and test Windows framework launcher")
        compliance = body.index("name: Generate exact backend NuGet legal corpus")
        self.assertLess(publish, launcher)
        self.assertLess(launcher, compliance)
        self.assertIn("XE-Local-AI-Engine.WindowsLauncher/XE-Local-AI-Engine.WindowsLauncher.csproj", body)
        self.assertIn("scripts/tests/windows-framework-launcher-smoke.ps1", body)
        self.assertIn("main-exe: XE-Local-AI-Engine.WindowsLauncher.exe", body)
        self.assertIn('--mainExe "${{ matrix.main-exe }}"', body)
        self.assertNotIn("--framework", body)
        self.assertIn("scripts/read-release-version.py --dotnet-runtime", body)
        self.assertIn("--windows-apphost-version", body)
        self.assertIn("--windows-apphost-license", body)
        self.assertIn("--windows-apphost-notices", body)

    def test_native_shell_is_published_with_separate_compliance_evidence(self) -> None:
        shell = self.package_source.index("name: Publish native shell (${{ matrix.rid }})")
        launcher = self.package_source.index("name: Build and test Windows framework launcher")
        self.assertLess(shell, launcher)
        self.assertIn("main-exe: XE-Local-AI-Engine.Desktop", self.package_source)
        self.assertIn("XE-Local-AI-Engine.Desktop/XE-Local-AI-Engine.Desktop.csproj", self.package_source)
        self.assertEqual(
            2,
            self.package_source.count(
                '--additional-deps-json "XE-Local-AI-Engine.Desktop/bin/Release/net10.0/'
                '${{ matrix.rid }}/XE-Local-AI-Engine.Desktop.deps.json"'
            ),
        )
        self.assertEqual(
            2,
            self.package_source.count(
                '--additional-bundle-input-manifest "${{ matrix.publish-dir }}/desktop-bundle-inputs.json"'
            ),
        )
        self.assertIn('--output "${{ matrix.publish-dir }}/desktop-bundle-inputs.json"', self.package_source)

    def test_terminal_client_is_published_with_separate_compliance_evidence(self) -> None:
        shell = self.package_source.index("name: Publish native shell (${{ matrix.rid }})")
        cli = self.package_source.index("name: Publish terminal client (${{ matrix.rid }})")
        compliance = self.package_source.index("name: Generate exact backend NuGet legal corpus")
        self.assertLess(shell, cli)
        self.assertLess(cli, compliance)
        self.assertIn("XE-Local-AI-Engine.Cli/XE-Local-AI-Engine.Cli.csproj", self.package_source)
        self.assertEqual(
            2,
            self.package_source.count(
                '--additional-deps-json "XE-Local-AI-Engine.Cli/bin/Release/net10.0/${{ matrix.rid }}/xe.deps.json"'
            ),
        )
        self.assertEqual(
            2,
            self.package_source.count(
                '--additional-bundle-input-manifest "${{ matrix.publish-dir }}/cli-bundle-inputs.json"'
            ),
        )
        self.assertIn('--output "${{ matrix.publish-dir }}/cli-bundle-inputs.json"', self.package_source)

    def test_windows_payload_does_not_claim_the_dotnet_library_license(self) -> None:
        self.assertNotIn("--dotnet-library-license", self.packaging)
        self.assertNotIn("DOTNET-LIBRARY-LICENSE.html", self.packaging)

    def test_prerelease_seed_download_is_explicit(self) -> None:
        download_block = re.search(
            r"name: Download previous release.*?(?=\n\s+- name:)", self.package_source, re.DOTALL
        )
        self.assertIsNotNone(download_block)
        body = download_block.group(0)
        self.assertIn('if [[ "${{ inputs.is-prerelease }}" == "true" ]]', body)
        self.assertIn("INCLUDE_PRERELEASE=true", body)
        self.assertIn('SEED_DIR="ReleaseSeed-${{ matrix.rid }}"', body)

    def test_the_delta_seed_never_goes_through_the_ten_release_vpk_window(self) -> None:
        # `vpk download github` wraps the same Velopack GithubSource that reads only the 10 newest releases,
        # so after 10 Development prereleases a tag release would find no win/linux predecessor.
        self.assertNotIn("vpk download", self.packaging)
        download_block = re.search(
            r"name: Download previous release.*?(?=\n\s+- name:)", self.package_source, re.DOTALL
        )
        self.assertIsNotNone(download_block)
        body = download_block.group(0)
        self.assertIn('FEED_NAME="releases.$VPK_CHANNEL.json"', body)
        self.assertIn("Accept: application/octet-stream", body)
        self.assertIn('select(.Type == "Full")', body)
        self.assertIn("expected exactly one previous full package", body)

    def test_the_delta_seed_is_verified_against_the_feed_hash(self) -> None:
        # The vpk CLI hash-checked its own seed. The pack step deletes this one before upload, so no later
        # gate ever sees these bytes and a corrupt base would ship a delta that cannot apply.
        download_block = re.search(
            r"name: Download previous release.*?(?=\n\s+- name:)", self.package_source, re.DOTALL
        )
        self.assertIsNotNone(download_block)
        body = download_block.group(0)
        self.assertIn("select(.FileName == $name) | .SHA256", body)
        self.assertIn("sha256sum --check --strict", body)
        self.assertIn("^[0-9a-f]{64}$", body)

    def test_previous_release_probe_matches_the_current_release_track(self) -> None:
        download_block = re.search(
            r"name: Download previous release.*?(?=\n\s+- name:)", self.package_source, re.DOTALL
        )
        self.assertIsNotNone(download_block)
        body = download_block.group(0)
        self.assertIn("--argjson include_pre", body)
        self.assertIn("$include_pre or (.prerelease == false)", body)

    def test_previous_full_package_is_removed_after_pack(self) -> None:
        pack_block = re.search(r"name: Pack portable artifact.*?(?=\n\s+- name:)", self.package_source, re.DOTALL)
        self.assertIsNotNone(pack_block)
        self.assertIn('rm -- "Releases-${{ matrix.rid }}/$PREVIOUS_NAME"', pack_block.group(0))

    def test_release_track_selects_the_matching_publish_flavor(self) -> None:
        self.assertIn("update-channel=tester", self.source)
        self.assertIn("update-channel=main", self.source)
        self.assertIn("-p:UpdateChannel=${{ inputs.update-channel }}", self.package_source)
        self.assertIn("Verify packaged update release track", self.package_source)

    def test_matrix_builds_but_does_not_upload_releases(self) -> None:
        build_job = re.search(r"\n  build-pack:\n(?P<body>.*)", self.package_source, re.DOTALL)
        self.assertIsNotNone(build_job)
        self.assertNotIn("vpk upload github", build_job.group("body"))
        self.assertIn("actions/upload-artifact", build_job.group("body"))

    def test_payload_source_map_gate_runs_on_every_rid_after_the_last_publish_and_before_pack(self) -> None:
        step = re.search(
            r"\n(?P<indent>\s+)- name: Verify payload carries no source maps\n(?P<body>.*?)(?=\n(?P=indent)- name:)",
            self.package_source,
            re.DOTALL,
        )
        self.assertIsNotNone(step)
        body = step.group("body")
        self.assertNotIn("if:", body)
        self.assertIn("shell: bash", body)
        self.assertIn("set -euo pipefail", body)
        self.assertIn("find \"${{ matrix.publish-dir }}\" -name '*.map'", body)
        self.assertIn("exit 1", body)
        gate = self.package_source.index("name: Verify payload carries no source maps")
        self.assertLess(self.package_source.index("name: Build and test Windows framework launcher"), gate)
        self.assertLess(gate, self.package_source.index("name: Generate and validate payload SPDX"))
        self.assertLess(gate, self.package_source.index("name: Pack portable artifact with Velopack"))

    def test_local_packaging_forbidden_artifact_lists_stay_in_step_and_reject_source_maps(self) -> None:
        rc_block = re.search(
            r"local forbidden=\((?P<body>.*?)\n\s*\)", PACKAGE_RC.read_text(encoding="utf-8"), re.DOTALL
        )
        win_block = re.search(
            r"\$forbiddenPublishArtifacts = @\((?P<body>.*?)\n\)",
            PACKAGE_TESTER_WIN.read_text(encoding="utf-8"),
            re.DOTALL,
        )
        self.assertIsNotNone(rc_block)
        self.assertIsNotNone(win_block)
        rc_entries = re.findall(r'"([^"|]+)\|([^"]+)"', rc_block.group("body"))
        win_entries = re.findall(r'Pattern = "([^"]+)";\s+Reason = "([^"]+)"', win_block.group("body"))
        self.assertGreater(len(rc_entries), 0)
        self.assertEqual(rc_entries, win_entries)
        self.assertIn(("*.map", "source map (debug artifact; production builds emit none)"), rc_entries)
        self.assertIn(
            ("training-scripts/**/test_*.py", "Python test module (repository only, never shipped)"), rc_entries
        )

    def test_payload_training_gate_runs_on_every_rid_after_the_last_publish_and_before_pack(self) -> None:
        step = re.search(
            r"\n(?P<indent>\s+)- name: Verify payload carries the training runtime without its tests\n"
            r"(?P<body>.*?)(?=\n(?P=indent)- name:)",
            self.package_source,
            re.DOTALL,
        )
        self.assertIsNotNone(step)
        body = step.group("body")
        self.assertNotIn("if:", body)
        self.assertIn("shell: bash", body)
        self.assertIn("set -euo pipefail", body)
        self.assertIn('scripts_dir="${{ matrix.publish-dir }}/training-scripts"', body)
        self.assertIn('[[ ! -f "$scripts_dir/train.py" ]]', body)
        self.assertIn("find \"$scripts_dir\" -name 'test_*.py'", body)
        self.assertEqual(2, body.count("exit 1"))
        gate = self.package_source.index("name: Verify payload carries the training runtime without its tests")
        self.assertLess(self.package_source.index("name: Build and test Windows framework launcher"), gate)
        self.assertLess(gate, self.package_source.index("name: Generate and validate payload SPDX"))
        self.assertLess(gate, self.package_source.index("name: Pack portable artifact with Velopack"))

    def test_publish_output_guard_refuses_a_planted_local_file_and_passes_the_linked_training_scripts(self) -> None:
        guard = re.search(
            r"^assert_publish_output_clean\(\) \{\n.*?^\}\n",
            PACKAGE_RC.read_text(encoding="utf-8"),
            re.DOTALL | re.MULTILINE,
        )
        self.assertIsNotNone(guard)

        def run_guard(publish_dir: Path) -> subprocess.CompletedProcess[str]:
            script = guard.group(0) + 'assert_publish_output_clean "$1"\n'
            return subprocess.run(
                ["bash", "-c", script, "guard", str(publish_dir)],
                capture_output=True,
                text=True,
                timeout=30,
                check=False,
            )

        assert_training_payload_guard(self, run_guard)

        for planted in (
            "training/base/a/config.json",
            "runtime/x",
            "external-apps/x",
            "model-lab/x",
            "models/x",
            "model-catalog-remote-cache.json",
        ):
            with self.subTest(planted=planted), tempfile.TemporaryDirectory() as root:
                publish_dir = Path(root)
                write_shipped_payload(publish_dir)
                clean = run_guard(publish_dir)
                self.assertEqual(0, clean.returncode, clean.stderr)

                local_file = publish_dir / planted
                local_file.parent.mkdir(parents=True, exist_ok=True)
                local_file.write_text("local", encoding="utf-8")
                leaked = run_guard(publish_dir)
                self.assertEqual(1, leaked.returncode, leaked.stdout)
                self.assertIn(planted.split("/")[0], leaked.stderr)

    def test_stage_guard_refuses_each_runtime_state_file_and_passes_a_hashed_spa_chunk(self) -> None:
        guard = re.search(
            r"^assert_no_runtime_state\(\) \{\n.*?^\}\n",
            PACKAGE_RC.read_text(encoding="utf-8"),
            re.DOTALL | re.MULTILINE,
        )
        self.assertIsNotNone(guard)

        def run_guard(stage: Path) -> subprocess.CompletedProcess[str]:
            return subprocess.run(
                ["bash", "-c", guard.group(0) + 'assert_no_runtime_state "$1"\n', "guard", str(stage)],
                capture_output=True,
                text=True,
                timeout=30,
                check=False,
            )

        for planted in (
            "node-settings.json",
            "vllm-models.json",
            "llama-verifications.json",
            "secrets/hf.enc",
            "cert.pin",
        ):
            with self.subTest(planted=planted), tempfile.TemporaryDirectory() as root:
                stage = Path(root)
                chunk = stage / "wwwroot" / "assets" / "node-settings-3f2a.js"
                chunk.parent.mkdir(parents=True)
                chunk.write_text("asset", encoding="utf-8")
                clean = run_guard(stage)
                self.assertEqual(0, clean.returncode, clean.stderr)

                state_file = stage / planted
                state_file.parent.mkdir(parents=True, exist_ok=True)
                state_file.write_text("{}", encoding="utf-8")
                leaked = run_guard(stage)
                self.assertEqual(1, leaked.returncode, leaked.stdout)
                self.assertIn(planted, leaked.stderr)

    @unittest.skipUnless(shutil.which("pwsh"), "pwsh is not on PATH; the Windows packager guard cannot run here")
    def test_windows_publish_output_guard_refuses_training_tests_and_requires_train_py(self) -> None:
        guard = re.search(
            r"^\$forbiddenPublishArtifacts = @\(\n.*?^Write-Host \">> Publish output carries[^\n]*\n",
            PACKAGE_TESTER_WIN.read_text(encoding="utf-8"),
            re.DOTALL | re.MULTILINE,
        )
        self.assertIsNotNone(guard)
        with tempfile.TemporaryDirectory() as script_root:
            script = Path(script_root) / "guard.ps1"
            # The raw message on stderr: pwsh's error view wraps and colours a thrown here-string.
            script.write_text(
                "param($publishDir)\n$ErrorActionPreference = 'Stop'\ntry {\n"
                + guard.group(0)
                + "} catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }\n",
                encoding="utf-8",
            )

            def run_guard(publish_dir: Path) -> subprocess.CompletedProcess[str]:
                return subprocess.run(
                    ["pwsh", "-NoProfile", "-NonInteractive", "-File", str(script), str(publish_dir)],
                    capture_output=True,
                    text=True,
                    timeout=60,
                    check=False,
                )

            assert_training_payload_guard(self, run_guard)

    def test_one_protected_serial_job_owns_explicit_bound_draft_creation(self) -> None:
        prepare_job = re.search(
            r"\n  prepare-release-draft:\n(?P<body>.*?)(?=\n  publish-release:)", self.source, re.DOTALL
        )
        self.assertIsNotNone(prepare_job)
        body = prepare_job.group("body")
        self.assertEqual(2, body.count("vpk upload github"))
        self.assertGreaterEqual(body.count('--tag "v$PACK_VERSION"'), 2)
        self.assertGreaterEqual(body.count('--targetCommitish "$GITHUB_SHA"'), 2)
        self.assertIn("--merge", body)
        self.assertNotIn("--publish", body)
        self.assertGreaterEqual(body.count("Download and verify complete remote draft"), 2)
        self.assertIn("gh release upload", body)
        self.assertNotIn("draft=false", body)
        self.assertIn("environment: open-source-release", body)
        self.assertIn("checksum-digest: ${{ steps.final.outputs.checksum-digest }}", body)
        self.assertIn('echo "checksum-digest=$CHECKSUM_DIGEST" >> "$GITHUB_OUTPUT"', body)

    def test_protected_publication_only_verifies_and_promotes_the_existing_draft(self) -> None:
        publish_job = re.search(r"\n  publish-release:\n(?P<body>.*)", self.source, re.DOTALL)
        self.assertIsNotNone(publish_job)
        body = publish_job.group("body")
        self.assertIn("environment: open-source-release", body)
        self.assertIn("needs: [version, prepare-release-draft]", body)
        self.assertIn("needs.prepare-release-draft.outputs.release-id", body)
        self.assertIn("needs.prepare-release-draft.outputs.checksum-digest", body)
        self.assertIn("draft=false", body)
        self.assertIn("scripts/release/verify-release-authority.py", body)
        self.assertIn("Verify anonymous repository availability before promotion", body)
        self.assertIn("sha256sum protected-remote/CHECKSUMS.sha256", body)
        self.assertIn('if [[ "$ACTUAL_CHECKSUM_DIGEST" != "$EXPECTED_CHECKSUM_DIGEST" ]]', body)
        self.assertLess(
            body.index("Verify anonymous repository availability before promotion"),
            body.index("Publish the already verified draft without replacing assets"),
        )
        for forbidden in ("vpk upload", "gh release upload", "dotnet publish", "vpk pack"):
            self.assertNotIn(forbidden, body)

    def test_compliance_and_authority_gates_run_before_publication(self) -> None:
        self.assertIn("scripts/compliance/sbom-tool.sh", self.packaging)
        self.assertEqual(1, self.source.count("scripts/release/verify-release-authority.py"))
        self.assertIn("RELEASE.spdx.json", self.source)
        self.assertIn("RELEASE-MANIFEST.json", self.source)
        self.assertIn("CHECKSUMS.sha256", self.source)
        self.assertIn("scripts/compliance/verify_remote_velopack_assets.py", self.source)
        self.assertEqual(2, self.source.count("scripts/release/verify-release-envelope.py"))

    def test_release_publishes_the_committed_openapi_contract_inside_the_envelope(self) -> None:
        copy = "cp XE-Local-AI-Engine.Client.React/openapi/v1.json remote-primary/openapi-v1.json"
        self.assertEqual(1, self.source.count(copy))
        self.assertLess(self.source.index(copy), self.source.index("scripts/compliance/sbom-tool.sh Generate"))
        upload = self.source[self.source.index('gh release upload "$TAG"') :]
        self.assertLess(upload.index("remote-primary/openapi-v1.json"), upload.index("--repo"))
        self.assertIn("test -f remote-final/openapi-v1.json", self.source)
        self.assertIn("test -f protected-remote/openapi-v1.json", self.source)

    def test_each_rid_generates_its_exact_backend_legal_corpus_before_spdx(self) -> None:
        corpus_command = "scripts/compliance/generate_backend_license_corpus.py"
        sbom_command = "scripts/compliance/sbom-tool.sh Generate"
        self.assertEqual(1, self.package_source.count(corpus_command))
        self.assertLess(self.package_source.index(corpus_command), self.package_source.index(sbom_command))
        self.assertIn("dotnet nuget-license", self.package_source)
        self.assertIn("--include-transitive", self.package_source)
        self.assertIn('--rid "${{ matrix.rid }}"', self.package_source)
        self.assertIn('--output-directory "${{ matrix.publish-dir }}"', self.package_source)
        self.assertEqual(
            2,
            self.package_source.count('--bundle-input-manifest "${{ matrix.publish-dir }}/bundle-inputs.json"'),
        )
        self.assertIn('--backend-manifest "${{ matrix.publish-dir }}/backend-components.json"', self.package_source)
        self.assertNotIn("--about-manifest", self.packaging)

    def test_publish_captures_embedded_and_loose_inputs_before_compliance_generation(self) -> None:
        publish_block = re.search(
            r"name: Publish \(\$\{\{ matrix\.rid \}\}\).*?(?=\n\s+- name:)", self.package_source, re.DOTALL
        )
        self.assertIsNotNone(publish_block)
        body = publish_block.group(0)
        self.assertIn("scripts/compliance/capture_bundle_inputs.targets", body)
        self.assertIn("-p:XeBundleInputEvidenceRaw=", body)
        self.assertIn("scripts/compliance/create_bundle_input_manifest.py", body)
        self.assertIn('--output "${{ matrix.publish-dir }}/bundle-inputs.json"', body)
        self.assertLess(body.index("dotnet publish"), body.index("create_bundle_input_manifest.py"))

    def test_sbom_tool_runs_on_net8_and_validation_is_explicit(self) -> None:
        self.assertGreaterEqual(self.packaging.count("dotnet-version: 8.0.x"), 2)
        self.assertEqual(2, self.packaging.count("scripts/compliance/sbom-tool.sh Validate"))
        self.assertGreaterEqual(self.packaging.count("-mi SPDX:2.2"), 2)
        self.assertIn("payload-sbom-validation-${{ matrix.rid }}.json", self.package_source)
        self.assertIn("release-envelope-validation.json", self.source)
        self.assertEqual(1, self.packaging.count("scripts/compliance/reconcile_payload_spdx.py"))
        self.assertIn('-bc "${{ matrix.publish-dir }}"', self.package_source)
        self.assertIn("-bc remote-primary", self.source)
        self.assertEqual(2, self.packaging.count('-ps "XE Local AI Engine contributors"'))
        self.assertNotIn('-ps "Organization: XE Local AI Engine contributors"', self.packaging)

    def test_version_job_does_not_depend_on_an_unconfigured_dotnet_runner(self) -> None:
        version_job = re.search(r"\n  version:\n(?P<body>.*?)(?=\n  build-pack:)", self.source, re.DOTALL)
        self.assertIsNotNone(version_job)
        self.assertNotIn("dotnet tool restore", version_job.group("body"))

    def test_release_delegates_packaging_to_the_shared_workflow(self) -> None:
        self.assertIn("uses: ./.github/workflows/package-velopack.yml", self.source)
        build_job = re.search(r"\n  build-pack:\n(?P<body>.*?)(?=\n  prepare-release-draft:)", self.source, re.DOTALL)
        self.assertIsNotNone(build_job)
        body = build_job.group("body")
        self.assertNotIn("vpk pack", body)
        self.assertNotIn("strategy:", body)
        self.assertIn("workflow_call:", self.package_source)
        for name in (
            "pack-version:",
            "update-channel:",
            "is-prerelease:",
            "source-sha:",
            "velopack-channel-suffix:",
            "require-tag-binding:",
            "release-notes-artifact:",
            "vpk-version:",
        ):
            self.assertIn(f"      {name}", self.package_source)

    def test_packaging_workflow_binds_the_tag_only_when_asked(self) -> None:
        guard = 'if [[ "${{ inputs.require-tag-binding }}" == "true" ]]'
        self.assertIn(guard, self.package_source)
        unconditional = 'test "$GITHUB_SHA" = "${{ inputs.source-sha }}"'
        self.assertIn(unconditional, self.package_source)
        self.assertLess(self.package_source.index(unconditional), self.package_source.index(guard))
        self.assertIn("require-tag-binding: true", self.source)

    def test_packaging_workflow_accepts_only_the_three_baked_channels(self) -> None:
        self.assertIn(
            'EXPECTED_DEFAULT_CHANNELS = {"main": "Stable", "tester": "Preview", "dev": "Development"}',
            self.package_source,
        )
        self.assertIn("unsupported update channel", self.package_source)
        self.assertIn('actual.get("DefaultChannel") != expected_default', self.package_source)
        self.assertNotIn("ReleaseTrack", self.package_source)

    def test_packaging_cross_checks_the_prerelease_flag_against_the_flavour(self) -> None:
        self.assertIn(
            'EXPECTED_PRERELEASE = {"main": "false", "tester": "true", "dev": "true"}',
            self.package_source,
        )
        self.assertIn('actual_prerelease = "${{ inputs.is-prerelease }}"', self.package_source)
        self.assertIn("packaged prerelease flag mismatch", self.package_source)

    def test_velopack_channel_is_the_os_name_plus_the_suffix(self) -> None:
        self.assertEqual(
            1,
            self.package_source.count("VPK_CHANNEL: ${{ matrix.os-short }}${{ inputs.velopack-channel-suffix }}"),
        )
        self.assertNotIn("matrix.vpk-channel", self.packaging)
        self.assertIn('--channel "$VPK_CHANNEL"', self.package_source)
        # One call site: `vpk pack`. The delta seed selects its release through the releases API instead.
        self.assertEqual(1, self.package_source.count('--channel "$VPK_CHANNEL"'))
        self.assertIn('FEED_NAME="releases.$VPK_CHANNEL.json"', self.package_source)
        self.assertIn("name: velopack-${{ matrix.os-short }}", self.package_source)
        self.assertIn('case "${{ inputs.velopack-channel-suffix }}" in', self.package_source)
        self.assertIn('""|-dev) ;;', self.package_source)

    def test_no_vpk_pack_invocation_carries_pre(self) -> None:
        blocks = re.findall(r"vpk pack \\\n(?:.*\\\n)*.*\n", self.packaging)
        self.assertGreaterEqual(len(blocks), 1)
        for block in blocks:
            self.assertNotIn(" --pre", block)
        # `--pre` is an upload-time flag, and release.yml still uses it there.
        self.assertIn("--pre", self.source)

    def test_both_release_paths_call_the_shared_packaging_workflow(self) -> None:
        call = "uses: ./.github/workflows/package-velopack.yml"
        self.assertEqual(1, self.source.count(call))
        self.assertEqual(1, self.dev_source.count(call))

    def test_dev_build_runs_the_shared_validation_gate(self) -> None:
        self.assertIn("uses: ./.github/workflows/build-and-test.yml", self.dev_source)
        validate = re.search(r"\n  validate:\n(?P<body>.*?)(?=\n  package:)", self.dev_source, re.DOTALL)
        self.assertIsNotNone(validate)
        body = validate.group("body")
        self.assertIn("needs: decide", body)
        self.assertIn("if: needs.decide.outputs.skip != 'true'", body)

    def test_dev_build_packs_the_dev_flavour_on_suffixed_channels(self) -> None:
        package = re.search(r"\n  package:\n(?P<body>.*?)(?=\n  publish:)", self.dev_source, re.DOTALL)
        self.assertIsNotNone(package)
        body = package.group("body")
        for value in (
            "update-channel: dev",
            "velopack-channel-suffix: -dev",
            "is-prerelease: 'true'",
            "require-tag-binding: false",
        ):
            self.assertIn(value, body)

    def test_dev_build_never_uploads_to_the_default_channels(self) -> None:
        self.assertEqual(0, self.dev_source.count("--channel win\n"))
        self.assertEqual(0, self.dev_source.count("--channel linux\n"))
        self.assertEqual(0, self.dev_source.count('--tag "v'))
        self.assertEqual(0, self.dev_source.count("refs/tags/v"))
        self.assertEqual(1, self.dev_source.count("--channel win-dev"))
        self.assertEqual(1, self.dev_source.count("--channel linux-dev"))

    def test_dev_build_joins_the_release_concurrency_lane(self) -> None:
        self.assertIn("group: official-release-${{ github.repository }}", self.dev_source)
        self.assertIn("cancel-in-progress: false", self.dev_source)

    def test_dev_build_has_no_environment_gate_and_writes_only_where_needed(self) -> None:
        self.assertEqual(0, self.dev_source.count("environment:"))
        self.assertEqual(2, self.dev_source.count("contents: write"))
        self.assertEqual(4, self.dev_source.count("contents: read"))

    def test_dev_build_clears_a_stale_draft_before_uploading(self) -> None:
        # A failed earlier run on the same UTC date leaves a draft under this tag; `vpk upload` then refuses the
        # name and the "exactly one release for tag" assertion fails, wedging every retry until the date rolls.
        self.assertIn("name: Remove stale drafts for this tag", self.dev_source)
        self.assertIn("select(.draft == true and .tag_name == $tag)", self.dev_source)
        self.assertIn('gh api --method DELETE "repos/$GITHUB_REPOSITORY/releases/$release_id"', self.dev_source)
        self.assertLess(
            self.dev_source.index("name: Remove stale drafts for this tag"),
            self.dev_source.index("vpk upload github"),
        )

    def test_dev_build_publishes_a_draft_before_promoting_it(self) -> None:
        self.assertEqual(2, self.dev_source.count("vpk upload github"))
        self.assertEqual(0, self.dev_source.count("--publish"))
        self.assertLess(
            self.dev_source.index("scripts/release/verify-release-envelope.py"),
            self.dev_source.index("draft=false"),
        )

    def test_dev_build_prune_never_deletes_tags_or_official_releases(self) -> None:
        self.assertIn("gh release delete", self.dev_source)
        self.assertEqual(0, self.dev_source.count("--cleanup-tag"))
        self.assertIn("dev/*) ;;", self.dev_source)
        self.assertIn('startswith("dev/")', self.dev_source)
        self.assertEqual(0, self.dev_source.count("--keep"))
        # Paginated: `gh release list --limit 200` hides the oldest dev/ rows once the v* line is long enough.
        self.assertNotIn("gh release list", self.dev_source)
        self.assertEqual(3, self.dev_source.count('gh api --paginate "repos/$GITHUB_REPOSITORY/releases?per_page=100"'))

    def test_dev_build_never_expands_a_computed_string_into_a_run_body(self) -> None:
        # Those values are refnames; `$`, backticks and parentheses in one would execute in the publish lane.
        bodies = re.findall(r"\n        run: \|\n(?P<body>(?:.*\n)*?)(?=\n?\s{6}- name:|\n\s{2}\w|\Z)", self.dev_source)
        self.assertGreaterEqual(len(bodies), 8)
        for body in bodies:
            self.assertNotIn("steps.identity.outputs", body)
            self.assertNotIn("needs.decide.outputs", body)

    def test_dev_build_is_scheduled_and_dispatchable_from_develop_only(self) -> None:
        self.assertIn("schedule:", self.dev_source)
        self.assertIn("cron:", self.dev_source)
        self.assertIn("workflow_dispatch:", self.dev_source)
        self.assertIn('test "$GITHUB_REF" = "refs/heads/develop"', self.dev_source)

    def test_dev_build_verifies_both_dev_feeds_after_publication(self) -> None:
        self.assertIn("for channel in win-dev linux-dev; do", self.dev_source)
        self.assertIn('--arg name "releases.$channel.json"', self.dev_source)
        self.assertIn('grep -F "$DEV_VERSION"', self.dev_source)

    def test_dev_build_anonymous_verification_retries_but_never_sends_a_token(self) -> None:
        step = re.search(
            r"- name: Verify anonymous Development release and both -dev feeds\n(?P<body>.*?)\n      - name:",
            self.dev_source,
            re.DOTALL,
        )
        self.assertIsNotNone(step)
        body = step.group("body")
        for credential in ("GH_TOKEN", "GITHUB_TOKEN", "secrets.", "Authorization", "gh api"):
            self.assertNotIn(credential, body)
        self.assertIn("for attempt in 1 2 3 4 5; do", body)
        self.assertNotIn("curl -f", body)

    def test_windows_test_job_is_advisory_and_never_passes_on_zero_tests(self) -> None:
        # Moved into build-and-test.yml as its own job: advisory because the required aggregate never
        # waits on it, and kept out of the release.yml/dev-build.yml calls, where any red job fails the caller.
        self.assertFalse(WINDOWS_WORKFLOW.exists(), "windows-tests.yml moved into build-and-test.yml")
        jobs = r"(?ms)^  {name}:\n(?P<body>.*?)(?=^  # |^  [a-z-]+:\n|\Z)"
        job = re.search(jobs.format(name="windows-tests"), self.build_source)
        self.assertIsNotNone(job)
        body = job.group("body")
        self.assertIn("    if: github.workflow == 'build-and-test'\n", body)
        self.assertIn("runs-on: windows-", body)
        self.assertRegex(body, r"(?m)^    timeout-minutes: \d+$")
        self.assertIn("tzutil /s", body)
        # Advisory: a newer push to the same ref cancels the older Windows run, develop included. The
        # workflow-level policy (never cancel non-PR runs of the required jobs) must stay as it is.
        self.assertIn(
            "    concurrency:\n      group: windows-tests-${{ github.ref }}\n      cancel-in-progress: true\n", body
        )
        self.assertIn("cancel-in-progress: ${{ github.event_name == 'pull_request' }}", self.build_source)
        aggregate = re.search(jobs.format(name="build-and-test"), self.build_source)
        self.assertIsNotNone(aggregate)
        needs = re.search(r"(?m)^    needs: \[(?P<jobs>[^\]]*)\]", aggregate.group("body"))
        self.assertIsNotNone(needs)
        self.assertNotIn("windows-tests", needs.group("jobs"))
        sandbox = re.search(jobs.format(name="windows-sandbox"), self.build_source)
        self.assertIsNotNone(sandbox)
        self.assertNotIn("WindowsJobObjectTreeKillTests", sandbox.group("body"))
        # Native TUnit hosts with a tree-node filter; `dotnet test` reports zero tests for TUnit here.
        self.assertNotRegex(body, r"(?m)^\s+dotnet test\b")
        self.assertNotIn(" --filter", body)
        self.assertIn("--treenode-filter", body)
        for hollow_guard in ("$exitCode -eq 8", "zero tests executed", "matched no test", "skipped as Windows-only"):
            self.assertIn(hollow_guard, body)

    def test_build_and_test_requires_one_passing_trx_per_sibling_project(self) -> None:
        block = re.search(r"(?ms)^          # One TRX per sibling.*?\n\n", self.build_source)
        self.assertIsNotNone(block)
        prelude = (
            "batched_module=XE-Local-AI-Engine.Tests\n"
            "test_projects=(a/XE-Local-AI-Engine.Tests.csproj b/XE-Local-AI-Engine.Cli.Tests.csproj"
            " c/XE-Local-AI-Engine.AI.Agent.Tests.csproj)\nexpected_siblings=2\n"
        )

        def trx(*rows: tuple[str, str]) -> str:
            units = "".join(f'<UnitTest id="{i}"><TestMethod className="C" name="M{i}" /></UnitTest>' for i, _ in rows)
            results = "".join(f'<UnitTestResult testId="{i}" testName="M{i}" outcome="{o}" />' for i, o in rows)
            return (
                '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
                f"<TestDefinitions>{units}</TestDefinitions><Results>{results}</Results></TestRun>"
            )

        good = trx(("a", "Passed"), ("b", "NotExecuted"))
        cases = {
            "one passing TRX each": (0, {"Cli.Tests/x.trx": good, "AI.Agent.Tests/x.trx": good}),
            "two in one project, none in the other": (1, {"Cli.Tests/x.trx": good, "Cli.Tests/y.trx": good}),
            "nothing passed": (1, {"Cli.Tests/x.trx": good, "AI.Agent.Tests/x.trx": trx(("a", "NotExecuted"))}),
            "a failed outcome": (
                1,
                {"Cli.Tests/x.trx": good, "AI.Agent.Tests/x.trx": trx(("a", "Passed"), ("b", "Failed"))},
            ),
            "a repeated test ID": (
                1,
                {"Cli.Tests/x.trx": good, "AI.Agent.Tests/x.trx": trx(("a", "Passed"), ("a", "Passed"))},
            ),
        }
        for name, (want, files) in cases.items():
            with self.subTest(name), tempfile.TemporaryDirectory() as root:
                for relative, text in files.items():
                    path = Path(root) / f"XE-Local-AI-Engine.{relative}"
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_text(text, encoding="utf-8")
                script = f"siblings_root={root}\n{prelude}{textwrap.dedent(block.group(0))}"
                run = subprocess.run(
                    ["bash", "-eo", "pipefail", "-c", script],
                    cwd=REPO_ROOT,
                    capture_output=True,
                    text=True,
                    timeout=60,
                    check=False,
                )
                self.assertEqual(want, run.returncode, run.stdout + run.stderr)

    def test_build_and_test_enrols_windows_written_solution_paths_by_file_name(self) -> None:
        block = re.search(
            r"(?ms)^          mapfile -t test_projects < <\(.*?is not enrolled from the solution\..*?\n          fi\n",
            self.build_source,
        )
        self.assertIsNotNone(block)
        slnx = (
            "<Solution>\n"
            '  <Project Path="XE-Local-AI-Engine.Tests\\XE-Local-AI-Engine.Tests.csproj"/>\n'
            '  <Project Path="XE-Local-AI-Engine.Cli.Tests\\XE-Local-AI-Engine.Cli.Tests.csproj"/>\n'
            "</Solution>\n"
        )
        with tempfile.TemporaryDirectory() as root:
            (Path(root) / "XE-Local-AI-Engine.slnx").write_text(slnx, encoding="utf-8")
            script = textwrap.dedent(block.group(0)) + "printf '%s\\n' \"${test_projects[@]}\"\n"
            run = subprocess.run(
                ["bash", "-eo", "pipefail", "-c", script],
                cwd=root,
                capture_output=True,
                text=True,
                timeout=60,
                check=False,
            )
        self.assertEqual(0, run.returncode, run.stdout + run.stderr)
        # basename then names each module, so the sibling TRX lookup goes to <leg>/<module>.
        self.assertEqual(
            [
                "XE-Local-AI-Engine.Cli.Tests/XE-Local-AI-Engine.Cli.Tests.csproj",
                "XE-Local-AI-Engine.Tests/XE-Local-AI-Engine.Tests.csproj",
            ],
            run.stdout.splitlines(),
        )

    def test_vpk_version_pin_is_consistent_across_every_release_surface(self) -> None:
        pins = [
            re.search(r'VPK_VERSION: "([^"]+)"', self.source),
            re.search(r'VPK_VERSION: "([^"]+)"', self.dev_source),
            re.search(r'vpk-version:.*?default: "([^"]+)"', self.package_source, re.DOTALL),
            re.search(r'<PackageVersion Include="Velopack" Version="([^"]+)"', self.package_versions),
        ]
        self.assertEqual(4, len([pin for pin in pins if pin is not None]))
        values = {pin.group(1) for pin in pins if pin is not None}
        self.assertEqual(1, len(values), f"Velopack pins drifted: {sorted(values)}")

    def test_git_cliff_pin_is_consistent_across_both_note_producers(self) -> None:
        pattern = r'GIT_CLIFF_VERSION: "([^"]+)"\n\s+GIT_CLIFF_SHA256: "([^"]+)"'
        release_pin = re.search(pattern, self.source)
        dev_pin = re.search(pattern, self.dev_source)
        self.assertIsNotNone(release_pin)
        self.assertIsNotNone(dev_pin)
        self.assertEqual(release_pin.groups(), dev_pin.groups())

    def test_ci_compares_the_live_backend_openapi_document(self) -> None:
        self.assertIn("pnpm install --frozen-lockfile", self.build_source)
        self.assertIn("scripts/openapi-live-check.sh", self.build_source)


if __name__ == "__main__":
    unittest.main()
