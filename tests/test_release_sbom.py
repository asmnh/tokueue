"""Run with python3 -B tests/test_release_sbom.py."""
import hashlib
import json
from pathlib import Path
import runpy
import tempfile
import unittest

release = runpy.run_path(str(Path(__file__).resolve().parents[1] / "scripts/release_sbom.py"))
DIGEST = "sha256:" + "1" * 64
REV = "a" * 40


def inventory(kind):
    component = {"type": "library", "name": "example", "version": "1.2.3",
                 "purl": f"pkg:{kind}/example@1.2.3", "properties": [{"name": "path", "value": "/private"}]}
    return {"bomFormat": "CycloneDX", "specVersion": "1.5",
            "components": [component, component, {"type": "file", "name": "local"}]}


class Bundle(unittest.TestCase):
    def test_inventory(self):
        for part, kind in (("api", "nuget"), ("ui", "npm"), ("image", "deb")):
            result = release["inventory"](inventory(kind), part, DIGEST)
            self.assertEqual(len(result["components"]), 1)
            self.assertEqual(result["metadata"]["component"]["version"], DIGEST)
            self.assertNotIn("/private", json.dumps(result))

    def test_bad_inventory(self):
        for doc in ({}, inventory("npm"), dict(inventory("nuget"), components=[])):
            with self.assertRaises(ValueError):
                release["inventory"](doc, "api", DIGEST)
        for field in ("version", "purl", "name"):
            doc = inventory("nuget")
            del doc["components"][0][field]
            with self.assertRaises(ValueError):
                release["inventory"](doc, "api", DIGEST)

    def test_binding(self):
        with tempfile.TemporaryDirectory() as work:
            folder = Path(work)
            for part, kind in (("api", "nuget"), ("ui", "npm"), ("image", "deb")):
                (folder / (part + ".json")).write_text(json.dumps(inventory(kind)))
            build = release["build"]
            for args in (("bad", DIGEST), (REV, "latest")):
                with self.assertRaises(ValueError):
                    build(folder, "asmnh/tokueue", *args, "100", "1")
            build(folder, "asmnh/tokueue", REV, DIGEST, "100", "1")
            manifest = json.loads((folder / "bundle/manifest.json").read_text())
            self.assertEqual(manifest["commit"], REV)
            self.assertEqual(manifest["image"], DIGEST)
            self.assertEqual(set(manifest["files"]), {"api.cdx.json", "ui.cdx.json", "image.cdx.json"})
            for name, digest in manifest["files"].items():
                self.assertEqual(hashlib.sha256((folder / "bundle" / name).read_bytes()).hexdigest(), digest)


if __name__ == "__main__":
    unittest.main()
