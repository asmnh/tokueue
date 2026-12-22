# Tokueue

[![CI/CD](https://github.com/asmnh/tokueue/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/asmnh/tokueue/actions/workflows/ci.yml)

Tokueue gives your llama.cpp machines one OpenAI-compatible Chat Completions endpoint. Clients ask for a model alias, and Tokueue queues each request until a matching machine has a free slot. It can stream the reply or send it to a webhook.

## Run a local completion

You'll need Docker, a PostgreSQL database and a running llama.cpp server. The example uses a Docker network called `tokueue-net`, a database at `tokueue-db` and a model served as `local` at `tokueue-llama:8081`. If you're starting from a GGUF file, [start the two backends](docs/running.md#start-the-example-backends) first.

**The default dashboard grants everyone who can reach it full administrator access**, including key management. Keep this example on a trusted network. Before exposing the service, [configure Zitadel and restrict the first login to the intended owner](docs/zitadel.md) or isolate both `/status` and `/api/status` from untrusted clients.

In the same shell, supply the database password in `POSTGRES_PASSWORD` and start the [published container](https://github.com/users/asmnh/packages/container/package/tokueue). For an existing database, set `Bootstrap__ApiKey` to its active key first. For a fresh database, the command generates a key. Save it for your clients.

```sh
export Bootstrap__ApiKey="${Bootstrap__ApiKey:-$(openssl rand -hex 32)}"
export ConnectionStrings__Postgres="Host=tokueue-db;Database=tokueue;Username=tokueue;Password=${POSTGRES_PASSWORD:?set the database password}"

docker run -d --platform linux/amd64 --name tokueue --network tokueue-net -p 127.0.0.1:8080:8080 \
  -e ConnectionStrings__Postgres -e Bootstrap__ApiKey \
  -e Routing__Nodes__local__BaseUrl=http://tokueue-llama:8081 \
  ghcr.io/asmnh/tokueue:latest
```

The published image targets AMD64. On ARM, use Docker’s AMD64 emulation or [build the image natively](docs/development.md#run-from-source).

Once the router starts, send a request to the default alias.

```sh
curl --fail-with-body --max-time 90 http://127.0.0.1:8080/v1/chat/completions \
  -H "Authorization: Bearer $Bootstrap__ApiKey" \
  -H 'Content-Type: application/json' \
  -d '{"model":"default","messages":[{"role":"user","content":"What is 2 + 2?"}],"max_tokens":32}'
```

The reply is in `choices[0].message.content`. For an OpenAI client, use `http://127.0.0.1:8080/v1` as the base URL and the same bearer key. Open [the dashboard](http://127.0.0.1:8080/status) to view queued work. To generate or rotate credentials, configure a persistent [encryption key](docs/zitadel.md#supply-runtime-settings).

- [Running Tokueue](docs/running.md) covers backends, routing, storage and stop-before-start upgrades.
- [Dashboard access](docs/zitadel.md) covers shared administration, optional Zitadel sign-in, API keys and first login.
- [Telemetry](docs/running.md#optional-telemetry) explains how to export traces and metrics to an OTLP collector.
- [Runtime discovery](docs/discovery.md) covers opt-in router discovery, memory telemetry and migration.
- [Calling the API](docs/api.md) covers streaming, scheduling hints and callbacks.
- [Development](docs/development.md) covers building from source and running tests.
