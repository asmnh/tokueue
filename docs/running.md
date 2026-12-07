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

The adapter targets [llama.cpp build 12977](https://github.com/ggml-org/llama.cpp/blob/1579b0254/tools/server/README.md). Fixed-model servers serve their loaded model. On a managed router, Tokueue can load and unload registered models. Give it exclusive control of residency. For local GGUFs, start llama.cpp with `--offline --no-models-autoload --slots`. Tokueue disables model downloads by default.

[File defaults](../src/Tokueue.Api/appsettings.json) are overridden by environment settings, then by supported entries in PostgreSQL's `RoutingOverrides` table. Restart to apply changes. Supply the connection string before startup. For first-time key setup, `Bootstrap__ApiKeyFile` accepts a mounted secret file in place of `Bootstrap__ApiKey`. Changing the bootstrap setting on a later start does not rotate the key.

## Storage and upgrades

The table applies to images containing the [async-only payload migration](../src/Tokueue.Data.Postgres/Migrations/20261207083603_AsyncOnlyPayloads.cs). Earlier images also stored synchronous prompts and replies. Check for `20261207083603_AsyncOnlyPayloads` in PostgreSQL’s `"__EFMigrationsHistory"` when running an older tag.

| Request mode | What survives a restart |
| --- | --- |
| Synchronous, including streaming | Routing metadata, execution status and metrics. The prompt, raw cache hint and reply stay in memory. An interrupted caller must submit again. |
| Async | The request, result and callback state. Queued work resumes. If inference had already started and its outcome is unknown, the default is an `execution_interrupted` callback. |

Retention is off by default. Set `Retention__Enabled=true` to purge eligible terminal submissions in batches. The defaults keep fulfilled records for 7 days and exhausted callbacks for 30. Status history survives submission purges. Upgrading from a version that stored synchronous payloads clears those bodies, outcomes and cache hints from the live database. Downgrading cannot recover them. Existing backups follow their own retention policy.

**Stop the old process before starting its replacement.** Run one instance per database. Drain traffic, stop the router, wait for it to exit, then start the new image against the same database. Startup applies migrations and reconciles unfinished work. Resume traffic when `GET /api/status/v1/health` reports `"routerReady": true`. For a repeatable deployment, use the published `sha-<full-commit>` image tag.

If a request waits, check `/status` for an offline rig or occupied slots. If the router exits at startup, check `docker logs tokueue` for database or configuration errors. Restrict both `/status` and `/api/status/v1/*` at your proxy if fleet labels, client activity and timing should stay private.
