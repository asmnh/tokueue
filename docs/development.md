# Development

Install the [.NET SDK specified by the repo](../global.json), Node.js 24 or newer, and a Docker-compatible engine. Run both test suites from the repository root.

```sh
dotnet test Tokueue.slnx -c Release
npm test --prefix src/Tokueue.Status.Web
```

The .NET build restores and bundles the Vue dashboard. Integration tests start disposable PostgreSQL containers and use a deterministic inference backend, so they run without model weights or a GPU.

CI runs the build and both test suites on pull requests. A passing push to `main` publishes `latest` and `sha-<full-commit>` to GHCR.

## Run from source

To build a native image, run `docker build -t tokueue:local .` from the repository root. In the README’s `docker run` command, use `tokueue:local` and omit `--platform linux/amd64`.

To run the API directly, start llama.cpp and PostgreSQL on addresses reachable from your host. Set `ConnectionStrings__Postgres`, the first-run bootstrap key, and `Routing__Nodes__local__BaseUrl` as in the [container example](../README.md#run-a-local-completion), using host addresses. Then start the API.

```sh
dotnet run --project src/Tokueue.Api -- --urls http://127.0.0.1:8080
```

For dashboard hot reload, run `TOKUEUE_STATUS_API_ORIGIN=http://127.0.0.1:8080 npm run dev --prefix src/Tokueue.Status.Web` in another shell and open `/status/` on the printed Vite address.

## Where to change things

| Code | Responsibility |
| --- | --- |
| [Api](../src/Tokueue.Api) | Host startup, admission, callbacks, status endpoints and retention |
| [Scheduler](../src/Tokueue.Scheduler) | Queue ranking, slot allocation, cache affinity and model residency |
| [Core](../src/Tokueue.Core) and [Data.Postgres](../src/Tokueue.Data.Postgres) | Submission types, durable state and EF migrations |
| [InferenceClient](../src/Tokueue.InferenceClient) and [LlamaCppInference](../src/Tokueue.LlamaCppInference) | Independent backend contract and llama.cpp adapter |
| [Status.Web](../src/Tokueue.Status.Web) | Vue dashboard |

Keep tests in the matching project under [tests](../tests). Commit a migration with any EF model change. Run `dotnet tool restore`, then `dotnet ef migrations add MigrationName --project src/Tokueue.Data.Postgres --startup-project src/Tokueue.Api`. See the [repository instructions](../AGENTS.md) for testing and dependency conventions.

## Release inventories

Each successful main image push is followed by the inventory job.
The GitHub Actions artifact named `release-sbom-RUN-ATTEMPT` uses the
run ID and attempt separated by a hyphen. It contains package-only
CycloneDX 1.5 lists for the Release NuGet graph, production npm lockfile
and published AMD64 image. The manifest binds the source commit, run,
image digest, UTC generation time and three document SHA-256 values.
The included GitHub attestation covers the exact manifest bytes.
Use the release workflow identity and main ref when verifying it.
The image is already published at this point. A failed inventory job
can be rerun separately. No dependency report gates publication.
