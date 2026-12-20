#!/usr/bin/env python3
"""
Check upstream PCL-Community/PCL-CE for new Release/Beta tags, merge the latest one into
our branch while preserving .github/workflows/, auto-resolving metadata/csproj bumps,
stamping PCL_Moli version metadata, and verifying all fork patches remain intact.
"""

from __future__ import annotations

import argparse
import os
import re
import subprocess
import sys
from functools import cmp_to_key
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
UPSTREAM_URL = "https://github.com/PCL-Community/PCL-CE.git"

# Files whose fork differences are purely mechanical (re-applied by stamp_version.py)
AUTO_RESTAMP_FILES = {
    "PCL.Launcher/Resources/metadata.json",
    "PCL.Launcher/PCL.Launcher.csproj",
}

TAG_SEMVER_RE = re.compile(
    r"^v(?P<major>0|[1-9]\d*)\.(?P<minor>0|[1-9]\d*)\.(?P<patch>0|[1-9]\d*)"
    r"(?:-(?P<pre>(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*))*))?$"
)


def run(cmd: list[str], *, check: bool = True, capture: bool = True) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        cmd,
        cwd=ROOT,
        text=True,
        capture_output=capture,
        check=check,
    )


def parse_semver_tag(tag: str) -> tuple[int, int, int, str] | None:
    match = TAG_SEMVER_RE.match(tag.strip())
    if not match:
        return None
    return (
        int(match.group("major")),
        int(match.group("minor")),
        int(match.group("patch")),
        match.group("pre") or "",
    )


def compare_prerelease(a: str, b: str) -> int:
    if a == b:
        return 0
    if not a:
        return 1
    if not b:
        return -1
    parts_a = a.split(".")
    parts_b = b.split(".")
    for id_a, id_b in zip(parts_a, parts_b):
        num_a = id_a.isdigit()
        num_b = id_b.isdigit()
        if num_a and num_b:
            diff = int(id_a) - int(id_b)
        elif num_a or num_b:
            diff = -1 if num_a else 1
        else:
            diff = -1 if id_a < id_b else (1 if id_a > id_b else 0)
        if diff != 0:
            return diff
    return len(parts_a) - len(parts_b)


def compare_tags(tag_a: str, tag_b: str) -> int:
    va = parse_semver_tag(tag_a)
    vb = parse_semver_tag(tag_b)
    assert va is not None and vb is not None
    for x, y in zip(va[:3], vb[:3]):
        if x != y:
            return x - y
    return compare_prerelease(va[3], vb[3])


def write_outputs(outputs: dict[str, str]) -> None:
    for key, value in outputs.items():
        print(f"[sync_upstream] {key}={value}")
    output_file = os.environ.get("GITHUB_OUTPUT")
    if not output_file:
        return
    with open(output_file, "a", encoding="utf-8") as fh:
        for key, value in outputs.items():
            clean = value.replace("\r", " ").replace("\n", " ")
            fh.write(f"{key}={clean}\n")


def ensure_upstream_remote() -> None:
    existing = run(["git", "remote"], check=True).stdout.splitlines()
    if "upstream" in existing:
        run(["git", "remote", "set-url", "upstream", UPSTREAM_URL])
    else:
        run(["git", "remote", "add", "upstream", UPSTREAM_URL])


def list_upstream_semver_tags() -> list[str]:
    res = run(["git", "ls-remote", "--tags", "--refs", UPSTREAM_URL, "refs/tags/v*"])
    tags: list[str] = []
    for line in res.stdout.splitlines():
        parts = line.split("\t")
        if len(parts) != 2:
            continue
        ref = parts[1].strip()
        if not ref.startswith("refs/tags/"):
            continue
        tag = ref.removeprefix("refs/tags/")
        if parse_semver_tag(tag) is not None:
            tags.append(tag)
    tags.sort(key=cmp_to_key(compare_tags))
    return tags


def list_origin_tags() -> set[str]:
    res = run(["git", "ls-remote", "--tags", "--refs", "origin", "refs/tags/v*"], check=False)
    if res.returncode != 0:
        return set()
    result: set[str] = set()
    for line in res.stdout.splitlines():
        parts = line.split("\t")
        if len(parts) == 2 and parts[1].startswith("refs/tags/"):
            result.add(parts[1].removeprefix("refs/tags/"))
    return result


def is_ancestor(ref: str, head: str = "HEAD") -> bool:
    res = run(["git", "merge-base", "--is-ancestor", ref, head], check=False)
    return res.returncode == 0


def preserve_local_workflows() -> None:
    """Keep our fork's .github/workflows/ intact so GITHUB_TOKEN can push without 'workflows' scope."""
    run(["git", "checkout", "HEAD", "--", ".github/workflows"], check=False)
    head_files = set(
        run(["git", "ls-tree", "-r", "--name-only", "HEAD", ".github/workflows"], check=False).stdout.splitlines()
    )
    index_files = set(
        run(["git", "ls-files", ".github/workflows"], check=False).stdout.splitlines()
    )
    extra_files = sorted(index_files - head_files)
    if extra_files:
        run(["git", "rm", "-f", "--", *extra_files], check=False)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--force-version", default="", help="Manually release current HEAD with this version")
    parser.add_argument("--configuration", default="Auto", choices=["Auto", "Release", "Beta"])
    args = parser.parse_args()

    force_version = args.force_version.strip().lstrip("vV")
    if force_version:
        config = args.configuration
        if config == "Auto":
            config = "Beta" if "-" in force_version else "Release"
        run([sys.executable, str(ROOT / "scripts/moli/verify_moli_patches.py")])
        write_outputs(
            {
                "should_release": "true",
                "version": force_version,
                "upstream_tag": "",
                "configuration": config,
                "conflict": "false",
                "conflict_files": "",
                "committed": "false",
            }
        )
        return 0

    ensure_upstream_remote()
    upstream_tags = list_upstream_semver_tags()
    origin_tags = list_origin_tags()
    if not upstream_tags:
        print("[sync_upstream] No upstream SemVer tags found.")
        write_outputs(
            {
                "should_release": "false",
                "version": "",
                "upstream_tag": "",
                "configuration": "",
                "conflict": "false",
                "conflict_files": "",
                "committed": "false",
            }
        )
        return 0

    run(["git", "fetch", "upstream", "--no-tags", "+refs/tags/v*:refs/upstream-tags/v*"])

    candidate: str | None = None
    for tag in reversed(upstream_tags):
        if tag in origin_tags:
            continue
        upstream_ref = f"refs/upstream-tags/{tag}"
        if is_ancestor(upstream_ref, "HEAD"):
            continue
        candidate = tag
        break

    if candidate is None:
        print(f"[sync_upstream] Already up to date (latest upstream tag: {upstream_tags[-1]}).")
        write_outputs(
            {
                "should_release": "false",
                "version": "",
                "upstream_tag": "",
                "configuration": "",
                "conflict": "false",
                "conflict_files": "",
                "committed": "false",
            }
        )
        return 0

    version = candidate.lstrip("vV")
    config = args.configuration
    if config == "Auto":
        config = "Beta" if "-" in version else "Release"

    print(f"[sync_upstream] Found new upstream tag: {candidate} (configuration={config})")
    upstream_ref = f"refs/upstream-tags/{candidate}"
    merge_res = run(["git", "merge", "--no-commit", "--no-ff", upstream_ref], check=False)

    if not (ROOT / ".git" / "MERGE_HEAD").exists():
        print(merge_res.stdout)
        print(merge_res.stderr, file=sys.stderr)
        raise RuntimeError(f"git merge failed to start for {candidate}")

    # 1. Preserve fork workflows (prevents GITHUB_TOKEN push rejection)
    preserve_local_workflows()

    # 2. Auto-resolve mechanical metadata/csproj conflicts by taking upstream + re-stamping
    unmerged = [
        f.strip()
        for f in run(["git", "diff", "--name-only", "--diff-filter=U"], check=False).stdout.splitlines()
        if f.strip()
    ]
    for rel in list(unmerged):
        if rel in AUTO_RESTAMP_FILES:
            print(f"[sync_upstream] Auto-resolving {rel} from upstream and re-stamping PCL_Moli metadata")
            run(["git", "checkout", "--theirs", "--", rel])
            run(["git", "add", "--", rel])

    remaining_unmerged = [
        f.strip()
        for f in run(["git", "diff", "--name-only", "--diff-filter=U"], check=False).stdout.splitlines()
        if f.strip()
    ]
    if remaining_unmerged:
        print(f"[sync_upstream] Merge conflict on files: {remaining_unmerged}", file=sys.stderr)
        run(["git", "merge", "--abort"], check=False)
        write_outputs(
            {
                "should_release": "false",
                "version": version,
                "upstream_tag": candidate,
                "configuration": config,
                "conflict": "true",
                "conflict_files": ", ".join(remaining_unmerged),
                "committed": "false",
            }
        )
        return 0

    # 3. Stamp version + branding and verify all PCL_Moli invariants
    run([sys.executable, str(ROOT / "scripts/moli/stamp_version.py"), "--version", version])
    verify_res = run([sys.executable, str(ROOT / "scripts/moli/verify_moli_patches.py")], check=False)
    if verify_res.returncode != 0:
        print(verify_res.stdout)
        print(verify_res.stderr, file=sys.stderr)
        run(["git", "merge", "--abort"], check=False)
        run(["git", "checkout", "--", "."], check=False)
        write_outputs(
            {
                "should_release": "false",
                "version": version,
                "upstream_tag": candidate,
                "configuration": config,
                "conflict": "true",
                "conflict_files": "verify_moli_patches_failed",
                "committed": "false",
            }
        )
        return 0

    run(["git", "add", "-A"])
    run(["git", "commit", "-m", f"chore(sync): sync upstream {candidate} into PCL_Moli"])

    write_outputs(
        {
            "should_release": "true",
            "version": version,
            "upstream_tag": candidate,
            "configuration": config,
            "conflict": "false",
            "conflict_files": "",
            "committed": "true",
        }
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
