#!/usr/bin/env bash
set -euo pipefail

[[ "$VERSION" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]] || exit 1
[[ "$REVISION" =~ ^[0-9a-f]{40}$ ]] || exit 1
image="ghcr.io/$GITHUB_REPOSITORY"
docker buildx imagetools create --tag "$image:$VERSION" "$image:sha-$REVISION"
