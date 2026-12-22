#!/usr/bin/env bash
set -euo pipefail

[[ "$VERSION" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]] || exit 1
[[ "$REVISION" =~ ^[0-9a-f]{40}$ ]] || exit 1
image="ghcr.io/$GITHUB_REPOSITORY"
docker buildx imagetools create --tag "$image:$VERSION-arm64" "$image:sha-$REVISION-arm64"
docker buildx imagetools create --tag "$image:$VERSION-amd64" --tag "$image:$VERSION" "$image:sha-$REVISION-amd64"
