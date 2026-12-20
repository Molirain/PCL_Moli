#!/usr/bin/env python3
"""Stamp PCL_Moli branding and version metadata into metadata.json and PCL.Launcher.csproj."""

from __future__ import annotations

import argparse
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
METADATA_PATH = ROOT / "PCL.Launcher" / "Resources" / "metadata.json"
CSPROJ_PATH = ROOT / "PCL.Launcher" / "PCL.Launcher.csproj"

SEMVER_RE = re.compile(
    r"^v?(?P<base>(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*))"
    r"(?:-(?P<suffix>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$"
)


def parse_version(raw: str) -> tuple[str, str, str]:
    match = SEMVER_RE.match(raw.strip())
    if not match:
        raise ValueError(f"Unsupported SemVer version string: {raw!r}")
    base = match.group("base")
    suffix = match.group("suffix") or ""
    full = f"{base}-{suffix}" if suffix else base
    return base, suffix, full


def update_metadata(base: str, suffix: str) -> None:
    data = json.loads(METADATA_PATH.read_text(encoding="utf-8"))
    data["name"] = "PCL_Moli"
    version = data.setdefault("version", {})
    version["base"] = base
    version["suffix"] = suffix
    METADATA_PATH.write_text(
        json.dumps(data, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )


def update_csproj(base: str, full: str) -> None:
    text = CSPROJ_PATH.read_text(encoding="utf-8")
    replacements = {
        "AssemblyTitle": "PCL_Moli",
        "Description": "PCL_Moli 的界面层",
        "Company": "Molirain",
        "Product": "PCL_Moli",
        "Version": full,
        "AssemblyVersion": f"{base}.0",
        "FileVersion": f"{base}.0",
        "InformationalVersion": full,
    }
    for tag, value in replacements.items():
        text, count = re.subn(
            rf"<{tag}>[^<]*</{tag}>",
            f"<{tag}>{value}</{tag}>",
            text,
            count=1,
        )
        if count != 1:
            raise RuntimeError(f"Expected <{tag}> in {CSPROJ_PATH}")
    CSPROJ_PATH.write_text(text, encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--version", required=True, help="SemVer string, e.g. 2.16.0 or 2.16.0-beta.1")
    args = parser.parse_args()

    base, suffix, full = parse_version(args.version)
    update_metadata(base, suffix)
    update_csproj(base, full)
    print(f"[stamp_version] Stamped PCL_Moli version={full} (base={base}, suffix={suffix!r})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
