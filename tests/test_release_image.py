"""Run with python3 -B tests/test_release_image.py."""
from pathlib import Path
import subprocess
import unittest


class ReleaseImage(unittest.TestCase):
    def test_promote(self):
        script = Path(__file__).resolve().parents[1] / "scripts/promote-image.sh"
        for version in ("latest", "v1.2", "v0.1.0", "v1.2.3-extra"):
            with self.subTest(version=version):
                result = subprocess.run(["bash", "-c", """
                    docker() { echo "$*"; }
                    source "$1"
                """, "test", str(script)], capture_output=True, text=True,
                    env={"VERSION": version, "GITHUB_REPOSITORY": "asmnh/tokueue",
                         "REVISION": "a" * 40})
                image = "ghcr.io/asmnh/tokueue"
                if version == "v0.1.0":
                    self.assertEqual(result.returncode, 0, result.stderr)
                    self.assertEqual(result.stdout.splitlines(), [
                        f"buildx imagetools create --tag {image}:v0.1.0-arm64 {image}:sha-{'a' * 40}-arm64",
                        f"buildx imagetools create --tag {image}:v0.1.0-amd64 --tag {image}:v0.1.0 {image}:sha-{'a' * 40}-amd64",
                    ])
                else:
                    self.assertNotEqual(result.returncode, 0)
                    self.assertEqual(result.stdout, "")


if __name__ == "__main__":
    unittest.main()
