#!/usr/bin/env python3
from __future__ import annotations

import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
CENTRAL_PACKAGES = REPO_ROOT / "Directory.Packages.props"
APPHOST_PROJECT = REPO_ROOT / "XE-Local-AI-Engine.AppHost" / "XE-Local-AI-Engine.AppHost.csproj"

ASPIRE_RELEASE_VERSION = "17.0.0"
ASPIRE_BROWSERS_VERSION = "17.0.0-preview.1.26567.5"
SQLITE_TOOLKIT_VERSION = "17.0.0"


def central_package_versions() -> dict[str, str]:
    root = ET.parse(CENTRAL_PACKAGES).getroot()
    return {
        package.attrib["Include"]: package.attrib["Version"]
        for package in root.findall(".//PackageVersion")
        if "Include" in package.attrib and "Version" in package.attrib
    }


def apphost_sdk() -> str | None:
    root = ET.parse(APPHOST_PROJECT).getroot()
    sdk = root.find("Sdk")
    return root.attrib.get("Sdk") or (sdk.attrib.get("Name") if sdk is not None else None)


class AspireVersionTupleContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.packages = central_package_versions()

    def test_apphost_uses_the_plain_sdk_not_the_obsolete_aspire_sdk(self) -> None:
        """Aspire 17 deprecates Aspire.AppHost.Sdk (ASPIRE012); the hosting package pins carry the version."""
        self.assertEqual("Microsoft.NET.Sdk", apphost_sdk())

    def test_stable_hosting_packages_share_release_version(self) -> None:
        versions = {
            name: self.packages[name]
            for name in ("Aspire.Hosting.AppHost", "Aspire.Hosting.Dotnet", "Aspire.Hosting.JavaScript")
        }

        self.assertEqual(
            {ASPIRE_RELEASE_VERSION},
            set(versions.values()),
            f"Aspire stable release tuple drifted: {versions}",
        )

    def test_browsers_package_uses_authoritative_servicing_build(self) -> None:
        browsers_version = self.packages["Aspire.Hosting.Browsers"]

        self.assertEqual(ASPIRE_BROWSERS_VERSION, browsers_version)
        self.assertTrue(
            browsers_version.startswith(f"{ASPIRE_RELEASE_VERSION}-preview."),
            f"Aspire.Hosting.Browsers left the {ASPIRE_RELEASE_VERSION} servicing family",
        )

    def test_community_toolkit_sqlite_pin_is_deliberate(self) -> None:
        """CommunityToolkit follows the Aspire release line, so only the exact pin is asserted.

        Nothing asserts the version differs from the Aspire release version: the two move together.
        """
        sqlite_version = self.packages["CommunityToolkit.Aspire.Hosting.Sqlite"]

        self.assertEqual(SQLITE_TOOLKIT_VERSION, sqlite_version)


if __name__ == "__main__":
    unittest.main()
