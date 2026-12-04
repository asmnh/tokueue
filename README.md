# Tokueue

Tokueue is an OpenAI-compatible LLM proxy in development for heterogeneous inference machines in a homelab. Milestone 1 admits chat completion requests and recovers durable work on startup. Tokueue runs as a single instance, with ephemeral state in memory and durable state in PostgreSQL.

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

Install the .NET SDK specified in `global.json` and start a Docker-compatible engine. From the repository root, run `dotnet test Tokueue.slnx`. Each source project has a matching xUnit v3 unit test project. The integration suite uses PostgreSQL Testcontainers to exercise migrations, admission, client disconnects, and durable recovery across restarts.

To run the API, use an existing PostgreSQL database and a role with schema migration privileges. Set the connection string in `src/Tokueue.Api/appsettings.Development.json` for local development or supply it through the environment. Keep passwords outside version control.

```sh
export ConnectionStrings__Postgres='Host=localhost;Database=tokueue;Username=tokueue;Password=YOUR_PASSWORD'
export Bootstrap__ApiKey='YOUR_HIGH_ENTROPY_BEARER_TOKEN'
dotnet run --project src/Tokueue.Api
```

On first initialization, supply one high-entropy bearer token in `Bootstrap__ApiKey` or the path to a mounted secret in `Bootstrap__ApiKeyFile`. Tokueue stores its SHA-256 verifier and records that initialization took place. Keep the token for clients. Later starts can omit both bootstrap settings. Each admission checks its key in PostgreSQL. Multiple active keys can coexist and each submission records its originating key ID. Setting `"RevokedAt"` on a key row in `"ApiKeys"` rejects new requests using that key immediately, even while the router is running. Startup will never reseed the revoked bootstrap key. Startup applies pending migrations before accepting traffic.

### Admission

Send `POST /v1/chat/completions` with `Authorization: Bearer …`, an application/json body, a configured `model` alias, and a nonempty `messages` array. The default configuration includes the alias `default`. Admission accepts text messages, image URL parts in user messages, and function tools and tool calls. It adds `vision` or `tool_use` to the required capabilities when the payload uses those features. Generation settings such as `temperature` and `response_format` are stored with the original JSON for validation and execution by a backend in a later milestone. The [submission contract](ROADMAP.md#submission-contract) describes the routing and attribution headers supported at admission.

- With `X-Async: true`, provide an absolute HTTP or HTTPS `X-CallbackUrl` without credentials or a fragment. After committing the request and its destination together, the API returns `201 Created` with `{"submission_id":"…"}`. Asynchronous work survives restart. Callback execution and destination policy arrive in a later milestone.
- Synchronous admissions remain queued and wait on the connection. A client disconnect releases the HTTP request and records its queued submission for abandonment. A single worker batches these updates and retries failed batches while PostgreSQL is unavailable. It preserves the disconnect time when the database recovers. Shutdown gives the worker a short drain. In-flight database commands that have yet to observe cancellation remain subject to the host's shutdown deadline. Startup abandons outstanding synchronous work from a previous instance and commits submission and dispatch-attempt recovery together before accepting traffic. Inference execution begins in milestone 2.
- Streaming, audio, legacy function calling, and web search return `unsupported_option`. Invalid requests use the OpenAI error envelope. The API adds a new `X-Request-Id` to every response and records it alongside the submission ID and accepting router instance ID.

### Routing configuration

Tokueue validates the effective routing configuration on startup. File defaults come first, followed by ASP.NET runtime configuration (environment variables and command-line overrides), then persisted values from `"RoutingOverrides"`. Unknown routing fields and malformed setting structures prevent startup across all three layers, including inside disabled groups. A disabled group can be staged without valid membership. The PostgreSQL connection and bootstrap settings come directly from ASP.NET configuration. Restart the router to activate changed settings.

`Routing:Nodes:<id>:BaseUrl` takes an HTTP or HTTPS URL. `Routing:Models:<id>` accepts `BackendModel`, `Nodes` and optional `Capabilities`. `Routing:Groups:<alias>` accepts exactly one of `Models` for explicit membership and `CapabilityTags` to select models that have all the listed tags. Each list uses comma-separated values. An override replaces the entire list, and an empty value clears it. Node and model IDs and aliases are case-insensitive. Backend model names and capability tags retain their original case.

For example, set `Routing__Nodes__local__BaseUrl` in the environment to change the default node's server address. The following persisted override disables the default alias, including when a runtime setting enables it.

```sql
INSERT INTO "RoutingOverrides" ("Key", "Value")
VALUES ('Routing:Groups:default:Enabled', 'false')
ON CONFLICT ("Key") DO UPDATE SET "Value" = EXCLUDED."Value";
```

When the model changes, generate the migration from the repository root.

```sh
dotnet tool restore
dotnet ef migrations add MigrationName --project src/Tokueue.Data.Postgres --startup-project src/Tokueue.Api
```

## Container

CI builds and tests pull requests. A passing build on `main` publishes `ghcr.io/asmnh/tokueue` with `latest` and `sha-<full-commit>` tags. The container listens on port 8080. Set `ConnectionStrings__Postgres` to a connection string with a database hostname reachable from the container. For a fresh database, set `Bootstrap__ApiKey` or mount a readable secret and point `Bootstrap__ApiKeyFile` at its path inside the container.

```sh
docker run --rm -p 8080:8080 \
  -e ConnectionStrings__Postgres -e Bootstrap__ApiKey ghcr.io/asmnh/tokueue:latest
```
