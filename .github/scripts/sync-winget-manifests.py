import json
import os
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory
from urllib.error import HTTPError
from urllib.request import HTTPRedirectHandler, Request, build_opener

import yaml


ORIGIN = "https://github.com/microsoft/winget-pkgs.git"
ENDPOINT = "https://panel.clinicapc.es/api/releases/winget-manifests"
MAX_BYTES = 24 * 1024 * 1024
MAX_YAML = 128 * 1024


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def api(key, data=None):
    request = Request(ENDPOINT, data, {"X-Release-Publish-Key": key, "Content-Type": "application/json"})
    with build_opener(NoRedirect()).open(request, timeout=60) as response:
        return json.load(response)


def manifest_directory(package_id):
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._+-]{1,199}", package_id) or any(
        not segment for segment in package_id.split(".")
    ):
        raise ValueError(f"Invalid package identifier: {package_id}")
    return Path("manifests", package_id[0].lower(), *package_id.split("."))


def collect(source, package_ids, remaining_bytes, remaining_count):
    manifests = []
    for package_id in package_ids:
        directory = source / manifest_directory(package_id)
        if not directory.is_dir():
            print(f"No manifest directory for {package_id}", flush=True)
            continue
        for version in sorted(directory.iterdir()):
            if not version.is_dir():
                continue
            path = version / f"{package_id}.installer.yaml"
            if not path.is_file():
                path = version / f"{package_id}.yaml"
            if not path.is_file():
                continue
            if path.is_symlink() or version.is_symlink():
                raise ValueError("Unexpected symbolic link in WinGet manifest repository")
            with path.open("rb") as file:
                body = file.read(MAX_YAML + 1)
            remaining_bytes -= len(body)
            remaining_count -= 1
            if len(body) > MAX_YAML or remaining_bytes < 0 or remaining_count < 0:
                raise ValueError("WinGet manifest size or count exceeds the VPS import limit")
            manifests.append({"wingetId": package_id, "version": version.name, "yaml": body.decode("utf-8-sig")})
    return manifests, remaining_bytes, remaining_count


def referenced_packages(manifests):
    for manifest in manifests:
        root = yaml.safe_load(manifest["yaml"])
        for installer in root["Installers"]:
            requirements = installer.get("Dependencies") or {}
            if not any(requirements.values()):
                requirements = root.get("Dependencies") or {}
            for package in requirements.get("PackageDependencies") or []:
                yield package["PackageIdentifier"]


def collect_closure(source, package_ids, include_dependencies):
    manifests = []
    seen = set()
    patterns = []
    pending = list(package_ids)
    remaining_bytes = MAX_BYTES
    remaining_count = 10000
    while pending:
        batch = []
        for package_id in pending:
            if package_id.lower() in seen:
                continue
            seen.add(package_id.lower())
            batch.append(package_id)
            directory = manifest_directory(package_id).as_posix()
            patterns.extend(f"/{directory}/*/{package_id}{suffix}.yaml" for suffix in (".installer", ""))
        if not batch:
            break
        if len(seen) > 10000:
            raise ValueError("Too many packages in the manifest closure")
        git(source, "sparse-checkout", "set", "--no-cone", "--stdin", input="\n".join(patterns) + "\n")
        found, remaining_bytes, remaining_count = collect(source, batch, remaining_bytes, remaining_count)
        manifests.extend(found)
        pending = list(referenced_packages(found)) if include_dependencies else []
    return manifests


def git(source, *args, **kwargs):
    return subprocess.run(["git", "-C", str(source), *args], check=True, text=True, **kwargs)


def synchronize(source, key):
    commit = git(source, "rev-parse", "HEAD", capture_output=True).stdout.strip()
    git(source, "checkout", "--detach", commit)
    for attempt in range(2):
        pack = api(key)
        includes_dependencies = "includesDependencies" in pack
        manifests = collect_closure(source, pack["ids"], includes_dependencies)
        data = json.dumps({
            "revision": pack["revision"], "generation": pack["generation"], "commit": commit, "manifests": manifests,
            "includesDependencies": includes_dependencies,
        }, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        if len(data) > MAX_BYTES:
            raise ValueError("WinGet JSON exceeds the VPS import limit")
        print(f"Submitting {len(manifests)} manifests from {commit} for revision {pack['revision']} "
              f"(includesDependencies={str(includes_dependencies).lower()}, {len(data)} bytes).", flush=True)
        try:
            saved = api(key, data)
        except HTTPError as error:
            if error.code != 409 or attempt != 0:
                raise SystemExit(f"VPS rejected the WinGet manifest import (HTTP {error.code}).") from None
            print("Pack revision or manifest generation changed. Reloading the pack once.", flush=True)
            continue
        covered = {item["wingetId"] for item in manifests}
        missing = [package_id for package_id in pack["ids"] if package_id not in covered]
        print(f"Imported {saved['count']} manifests from {commit} for revision {saved['revision']}.", flush=True)
        if missing:
            print("::warning::Packages awaiting manifests: " + ", ".join(missing), flush=True)
        return


def main():
    key = os.environ.get("PUBLISH_KEY")
    if not key:
        raise SystemExit("Missing release publish key")
    with TemporaryDirectory() as work:
        source = Path(work) / "winget"
        subprocess.run(["git", "clone", "--depth=1", "--single-branch", "--no-checkout",
                        "--filter=blob:none", ORIGIN, str(source)], check=True)
        git(source, "sparse-checkout", "set", "--no-cone", "--stdin", input="/.gitignore\n")
        synchronize(source, key)


if __name__ == "__main__":
    main()
