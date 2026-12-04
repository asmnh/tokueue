# Tokueue

Tokueue is a scaffold for an OpenAI-compatible LLM proxy that routes requests to heterogeneous inference machines in a homelab. It targets a single running instance, with ephemeral state in memory and durable state in PostgreSQL. The API currently starts the host and applies database migrations. Proxy endpoints and scheduling behavior are still to come.

The [development roadmap](ROADMAP.md) covers the submission contract, scheduler, callback delivery and acceptance tests.

## Solution

| Project | Responsibility |
| --- | --- |
| Api | ASP.NET Core host, configuration and startup |
| Core | Shared types and contracts |
| Scheduler | Scheduling logic |
| Data.Postgres | EF Core context and PostgreSQL migrations |
| InferenceClient | Backend client contracts, independent of other projects |
| LlamaCppInference | llama.cpp adapter for InferenceClient |

## Develop

Install the .NET SDK specified in `global.json` and start a Docker-compatible engine. From the repository root, run `dotnet test Tokueue.slnx`. Each source project has a matching xUnit v3 unit test project. The integration suite starts PostgreSQL with Testcontainers and exercises API startup twice against the same database.

To run the API, use an existing PostgreSQL database and a role with schema migration privileges. Set the connection string in `src/Tokueue.Api/appsettings.Development.json` for local development or supply it through the environment. Keep passwords outside version control.

```sh
export ConnectionStrings__Postgres='Host=localhost;Database=tokueue;Username=tokueue;Password=YOUR_PASSWORD'
dotnet run --project src/Tokueue.Api
```

ASP.NET loads `appsettings.json`, then environment-specific settings, environment variables and command-line overrides in increasing priority. Future mutable settings can use database overrides. The initial migration establishes EF migration history on startup and leaves the application schema empty.

When the model changes, generate the migration from the repository root.

```sh
dotnet tool restore
dotnet ef migrations add MigrationName --project src/Tokueue.Data.Postgres --startup-project src/Tokueue.Api
```

## Container

CI builds and tests pull requests. A passing build on `main` publishes `ghcr.io/asmnh/tokueue` with `latest` and `sha-<full-commit>` tags. The container listens on port 8080. Set `ConnectionStrings__Postgres` to a connection string with a database hostname reachable from the container.

```sh
docker run --rm -p 8080:8080 -e ConnectionStrings__Postgres ghcr.io/asmnh/tokueue:latest
```
