"""Create a package-only CycloneDX bundle. Bind all files to the published digest."""
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import re
import sys


def inventory(doc, part, digest):
    if doc.get("bomFormat") != "CycloneDX" or doc.get("specVersion") != "1.5":
        raise ValueError("Expected CycloneDX 1.5")
    packages = {}
    for entry in doc["components"]:
        if entry["type"] in ("file", "operating-system"):
            continue
        purl = entry.get("purl", "")
        kinds = {"api": ("nuget",), "ui": ("npm",), "image": ("deb", "nuget", "golang", "apk", "rpm")}
        if not any(purl.startswith("pkg:" + kind + "/") for kind in kinds[part]):
            raise ValueError("Unexpected package type")
        if not entry.get("version") or not entry.get("name"):
            raise ValueError("Missing package name or version")
        packages[purl] = {"type": "library", "name": entry["name"], "version": entry["version"],
                          "purl": purl, "bom-ref": purl}
    if not packages:
        raise ValueError("No packages")
    return {"bomFormat": "CycloneDX", "specVersion": "1.5", "version": 1,
            "metadata": {"component": {"type": "container" if part == "image" else "application",
                                       "name": "Tokueue " + part, "version": digest}},
            "components": [packages[key] for key in sorted(packages)]}


def build(folder, repo, commit, image, run, attempt):
    if not re.fullmatch("[0-9a-f]{40}", commit) or not re.fullmatch("sha256:[0-9a-f]{64}", image):
        raise ValueError("Expected immutable revision and image")
    target = folder / "bundle"
    target.mkdir()
    manifest = {"schema": 1, "repository": repo, "commit": commit, "image": image,
                "run": run, "attempt": attempt, "created": datetime.now(timezone.utc).isoformat(), "files": {}}
    for part in ("api", "ui", "image"):
        doc = json.loads((folder / (part + ".json")).read_bytes())
        raw = json.dumps(inventory(doc, part, image), sort_keys=True).encode()
        name = part + ".cdx.json"
        (target / name).write_bytes(raw)
        manifest["files"][name] = hashlib.sha256(raw).hexdigest()
    (target / "manifest.json").write_text(json.dumps(manifest, sort_keys=True) + "\n")


if __name__ == "__main__":
    build(Path(sys.argv[1]), *sys.argv[2:])
