#!/usr/bin/env python3
"""Verify that all PCL_Moli customizations remain intact (especially after upstream merges)."""

from __future__ import annotations

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def check_contains(rel_path: str, expected: str, label: str, errors: list[str]) -> None:
    path = ROOT / rel_path
    if not path.exists():
        errors.append(f"[{label}] Missing file: {rel_path}")
        return
    content = path.read_text(encoding="utf-8")
    if expected not in content:
        errors.append(f"[{label}] Expected {expected!r} in {rel_path}")


def check_not_contains(rel_path: str, forbidden: str, label: str, errors: list[str]) -> None:
    path = ROOT / rel_path
    if not path.exists():
        errors.append(f"[{label}] Missing file: {rel_path}")
        return
    content = path.read_text(encoding="utf-8")
    if forbidden in content:
        errors.append(f"[{label}] Found forbidden upstream reference {forbidden!r} in {rel_path}")


def main() -> int:
    errors: list[str] = []

    # 1. Region restriction removed (Mainland China download/install/repair/modpack)
    check_contains(
        "PCL.Core/App/Region/RegionPolicy.cs",
        "public bool IsRestricted => false;",
        "region-policy",
        errors,
    )
    check_contains(
        "PCL.Launcher/UI/Bridges/RestrictedFeaturesBridge.cs",
        "moli-unrestricted",
        "region-bridge",
        errors,
    )

    # 2. Branding & Moli badge
    check_contains(
        "PCL.Launcher/Views/Shell/TitleBar.axaml",
        'Text="Moli"',
        "titlebar-badge",
        errors,
    )
    check_contains(
        "PCL.Launcher/Views/MainWindow.axaml",
        'Title="PCL_Moli"',
        "mainwindow-title",
        errors,
    )
    check_contains(
        "PCL.Core/App/Localization/Lang.cs",
        "MoliBrandRewriter.Rewrite(",
        "lang-brand-rewriter",
        errors,
    )
    metadata = json.loads((ROOT / "PCL.Launcher/Resources/metadata.json").read_text(encoding="utf-8"))
    if metadata.get("name") != "PCL_Moli":
        errors.append(f"[metadata-name] Expected name='PCL_Moli', got {metadata.get('name')!r}")

    # 3. Updater redirected to Molirain/PCL_Moli
    check_contains(
        "PCL.Launcher.Core/Updates/UpdateManager.cs",
        'new UpdatesGitHubReleaseModel("Molirain", "PCL_Moli")',
        "updater-source",
        errors,
    )
    check_not_contains(
        "PCL.Launcher.Core/Updates/UpdateManager.cs",
        "PCL2_CE_Server",
        "updater-no-upstream",
        errors,
    )
    check_not_contains(
        "PCL.Launcher.Core/Updates/UpdateManager.cs",
        "s3.pysio.online",
        "updater-no-upstream-minio",
        errors,
    )
    check_contains(
        "PCL.Launcher/ViewModels/Setup/PageSetupUpdateViewModel.cs",
        "https://github.com/Molirain/PCL_Moli/releases/tag/v",
        "updater-releases-url",
        errors,
    )
    check_contains(
        "PCL.Core.SourceGenerators/EnvironmentInteropGenerator.cs",
        '"PCL_MOLI_UPDATE_TOKEN"',
        "secret-generator-update-token",
        errors,
    )
    check_contains(
        "PCL.Core/App/Secrets.cs",
        "MoliUpdateToken",
        "secrets-update-token",
        errors,
    )

    if errors:
        print("[verify_moli_patches] FAILED:", file=sys.stderr)
        for err in errors:
            print(f"  - {err}", file=sys.stderr)
        return 1

    print("[verify_moli_patches] All PCL_Moli invariants verified OK.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
