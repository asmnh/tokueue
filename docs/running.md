# Running Tokueue

## Start the example backends

For a fresh local setup, set `MODEL_FILE` to the absolute path of a chat-capable GGUF you already have. These containers stay on a private Docker network. PostgreSQL keeps its data in a named volume.

```sh
export MODEL_FILE=/absolute/path/to/chat-model.gguf
export POSTGRES_PASSWORD="$(openssl rand -hex 24)"
docker network create tokueue-net
docker run -d --name tokueue-db --network tokueue-net \
  -e POSTGRES_DB=tokueue -e POSTGRES_USER=tokueue -e POSTGRES_PASSWORD \
  -v tokueue-postgres:/var/lib/postgresql postgres:18-alpine

docker run -d --name tokueue-llama --network tokueue-net \
  --mount "type=bind,source=$MODEL_FILE,target=/models/chat.gguf,readonly" \
  ghcr.io/ggml-org/llama.cpp:server \
  --model /models/chat.gguf --alias local --host 0.0.0.0 --port 8081 --slots
```

Save the database password. Wait for PostgreSQL to accept connections (`docker exec tokueue-db pg_isready -U tokueue`) and for the model to load (`docker logs tokueue-llama`). Continue with [the router and first request](../README.md#run-a-local-completion) in the same shell.

## Point at your own fleet

A **node** identifies a llama.cpp server. A **model** maps its exact backend model name or alias to one or more nodes. A **group** is the alias clients send in the request. The defaults route the group `default` to the model `local` on the node `local`. To point it at another machine, pass the URL and alias when starting the router container.

```sh
-e Routing__Nodes__local__BaseUrl=http://rig.lan:8081 \
-e Routing__Models__local__BackendModel=my-gguf-alias
```

For a second machine serving the same model, set `Routing__Nodes__second__BaseUrl` and `Routing__Models__local__Nodes=local,second`. Set each node's `MaxSlots` to match llama.cpp parallelism. Tag a model via `Routing__Models__local__Capabilities=vision,tool_use` only if it supports those inputs.

Route all inference traffic through one Tokueue instance. Tokueue assumes exclusive access to each backend. For each physical model it counts the larger of the observed busy slots and its own executing requests, then adds pending reservations. Model aliases share those counts. The rig limit applies across all models on the machine.

The adapter targets [llama.cpp build 12977](https://github.com/ggml-org/llama.cpp/blob/1579b0254/tools/server/README.md). Fixed-model servers serve their loaded model. On a managed router, Tokueue can load and unload registered models. Give it exclusive control of residency. For local GGUFs, start llama.cpp with `--offline --no-models-autoload --slots`. Tokueue disables model downloads by default.

[File defaults](../src/Tokueue.Api/appsettings.json) are overridden by environment settings, then by supported entries in PostgreSQL's `RoutingOverrides` table. Restart to apply changes. Supply the connection string before startup. For first-time key setup, `Bootstrap__ApiKeyFile` accepts a mounted secret file in place of `Bootstrap__ApiKey`. Changing the bootstrap setting on a later start does not rotate the key.

For opt-in [runtime model discovery](discovery.md), verify the enriched inventory and revision checks before switching a node.

## Storage and upgrades

The table applies to images containing the [async-only payload migration](../src/Tokueue.Data.Postgres/Migrations/20261207083603_AsyncOnlyPayloads.cs). Earlier images also stored synchronous prompts and replies. Check for `20261207083603_AsyncOnlyPayloads` in PostgreSQL’s `"__EFMigrationsHistory"` when running an older tag.

| Request mode | What survives a restart |
| --- | --- |
| Synchronous, including streaming | Routing metadata, execution status and metrics. The prompt, raw cache hint and reply stay in memory. An interrupted caller must submit again. |
| Async | The request, result and callback state. Queued work resumes. If inference had already started and its outcome is unknown, the default is an `execution_interrupted` callback. |

Retention is off by default. Set `Retention__Enabled=true` to purge eligible terminal submissions in batches. The defaults keep fulfilled records for 7 days and exhausted callbacks for 30. Status history survives submission purges. Upgrading from a version that stored synchronous payloads clears those bodies, outcomes and cache hints from the live database. Downgrading cannot recover them. Existing backups follow their own retention policy.

**Before upgrading from an anonymous read-only dashboard**, restrict access to the dashboard and status API. The new shared dashboard grants full administration by default. Choose [shared access or OIDC](zitadel.md) and back up PostgreSQL and any existing API key encryption key. Startup adds dashboard accounts and request timing columns, and backfills attribution and timings where submission data remains. Existing bootstrap keys keep working. For rollback, retain the previous image and matching pre-upgrade backup.

**Stop the old process before starting its replacement.** Run one instance per database. Drain traffic, stop the router, wait for it to exit, then start the new image against the same database. Startup applies migrations and reconciles unfinished work. Resume traffic when `GET /api/status/v1/health` reports `"routerReady": true`. Supply a valid dashboard access token when OIDC is enabled. For a repeatable deployment, use the published `sha-<full-commit>` image tag.

If a request waits, open `/status`. **Dispatch capacity** shows how many additional requests each model can accept, including requests that need a model load. Models share rig capacity, so their counts cannot be added together. **Queue & wait** shows the current reasons by latency class for the selected group and mode. Reasons reflect the latest scheduler sample of up to 256 requests. The dashboard flags stale or partial samples. If the router exits at startup, check `docker logs tokueue` for database or configuration errors. Use [the dashboard setup guide](zitadel.md) for sign-in, permissions and API key management.

## Verify an upgrade

Check `/status` and the health endpoint before reopening traffic. The following example assumes shared access on loopback. With OIDC, add a dashboard bearer token to the health request. The model catalog always uses an inference key.

```sh
curl --fail-with-body http://127.0.0.1:8080/api/status/v1/health
curl --fail-with-body http://127.0.0.1:8080/v1/models -H "Authorization: Bearer $Bootstrap__ApiKey"
```

Check `routerReady` in the response body. Then send a [chat completion](../README.md#run-a-local-completion) and confirm its result in **Submission history**. Check any existing key assignments after signing in. Earlier history without a recoverable key is visible only to administrators.

## Optional telemetry

Set `Telemetry__Endpoint` to an OTLP HTTP base URL. Omit it or leave it empty to disable export. The exporter appends `/v1/traces` and `/v1/metrics` under the supplied path and sends protobuf over HTTP or HTTPS. Use HTTPS across untrusted networks. Credentials, query strings and fragments are rejected.

```sh
export Telemetry__Endpoint=https://collector.example/otlp
export OTEL_RESOURCE_ATTRIBUTES='service.instance.id=router-1,cluster=example,namespace=tokueue,environment=production'
```

By default the service name is `tokueue` and the instance ID is generated at startup. Set `OTEL_SERVICE_NAME` or `OTEL_RESOURCE_ATTRIBUTES` for custom labels. Keep secrets out of labels. The exporter sends
fixed-name spans and numeric measurements without prompts, completions,
request headers or backend messages. Chat spans start a fresh trace and
log the trace ID for correlation. The backend gauges count each physical endpoint once. A reachable cold router is available.

- `tokueue_backend_available` is 1 when any physical machine has a fresh ready observation. Use the dashboard for individual machine outages.
- `tokueue_model_resident` and `tokueue_model_loading` are counts, including observed workers outside public groups. Sleeping workers are separate. Alert on availability independently of zero residency.
- `tokueue_discovery_scans`, `tokueue_discovery_changes` and `tokueue_discovery_failures` are cumulative counters. `tokueue_discovery_excluded` is a gauge of excluded inventory rows. Alert on sustained failures or unexpected exclusions. No model or node labels are added.

## Request history

The **Requests** table shows active work. **Include queued** adds unassigned requests when no rig or model is selected. **Include past** shows completed, failed and abandoned requests from the most recent processing starts. Set `Status:RequestHistorySize` in app settings or `Status__RequestHistorySize` in the environment before startup. The default is 50 across all sources. Zero disables the buffer. Restarting clears it. Dashboard key permissions and route filters apply to the results.

In **Submission history**, choose **Abandoned** for drop counts by admission time and source. Queue time includes preparation. Processing and time to first token (TTFT) start at dispatch. Total time runs from admission to completion or disconnect. A request dropped before dispatch contributes to queue and total time only, alongside its input size in bytes. Averages skip unavailable measurements, including TTFT when no streamed output was observed. Historical counts survive request cleanup and restarts.
