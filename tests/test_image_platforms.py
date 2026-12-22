from pathlib import Path
import unittest


class ImagePlatforms(unittest.TestCase):
    def test_published_tags_and_default_digest(self):
        root = Path(__file__).resolve().parents[1]
        for workflow in (root / ".github/workflows").glob("*ci.yml"):
            with self.subTest(workflow=workflow.name):
                job = workflow.read_text().split("  publish:\n")[1].split("\n\n")[0]
                self.assertIn("digest: ${{ steps.image.outputs.digest }}", job)
                self.assertIn("IMAGE: ghcr.io/${{ github.repository }}", job)
                _, arm, amd = job.split("uses: docker/build-push-action@")
                for build, arch in [(arm, "arm64"), (amd, "amd64")]:
                    self.assertIn(f"platforms: linux/{arch}", build)
                    self.assertIn("push: true", build)
                    tags = [line.strip() for line in build.split("tags: |")[1].splitlines()
                            if line.startswith("            ")]
                    suffixes = ["-amd64", ""] if arch == "amd64" else ["-arm64"]
                    self.assertCountEqual(tags, [
                        "${{ env.IMAGE }}:" + tag + suffix
                        for suffix in suffixes for tag in ("latest", "sha-${{ github.sha }}")
                    ])
                self.assertIn("id: image\n", amd)


if __name__ == "__main__":
    unittest.main()
