# Tokueue

Tokueue is an OpenAI-compatible LLM proxy for homelab inference machines. It runs streaming and non-streaming Chat Completions across llama.cpp machines, manages model residency on compatible routers, and delivers asynchronous results to configured callback recipients. Tokueue runs as a single instance, with in-memory HTTP waiters and durable state in PostgreSQL.

The [development roadmap](ROADMAP.md) covers the submission contract, scheduler, callback delivery and acceptance tests.

## Deployment lifecycle and data

Run one long-lived Tokueue process per PostgreSQL database. The router owns the live HTTP connections, scheduler reservations and model-control operations for its fleet. Keep the database on persistent storage when replacing the process or container.

**Use stop-before-start for restarts and upgrades.** Stop routing new traffic to the old process, allow any synchronous calls you want to finish to drain, then stop it and wait for it to exit. Start the replacement against the same database. For Kubernetes, use one replica with a `Recreate` deployment strategy. Overlapping processes can abandon each other's live requests and recover callbacks that are still being delivered.

Startup applies EF migrations and reconciles interrupted work before accepting traffic. Wait for `routerReady: true` from `GET /api/status/v1/health` before restoring traffic. An interrupted synchronous call ends with its connection. Queued async work resumes, interrupted inference follows the configured retry policy, and committed results remain available for callback delivery.

| Mode | In process | In PostgreSQL |
| --- | --- | --- |
| Synchronous, including streaming | Request body, prompt cache hint, backend reply or error, and outgoing stream chunks | Submission status, routing and attribution metadata, timestamps, demand and measured performance |
| Asynchronous | Active dispatch and delivery operations | Request body, routing inputs, outcome and callback state needed to resume across restarts |

The upgrade to async-only payload storage clears existing synchronous request bodies, outcomes and cache hints from the live database, including completed calls. Downgrading cannot restore that content. Earlier backups and archived PostgreSQL logs follow their own retention policies. Async payloads remain until eligible for [submission retention](#submission-retention), which is disabled by default.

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

Install the .NET SDK specified in `global.json` and start a Docker-compatible engine. From the repository root, run `dotnet test Tokueue.slnx`. Each source project has a matching xUnit v3 unit test project. The integration suite uses PostgreSQL Testcontainers and a deterministic inference backend to exercise startup, admission, dispatch, failure, disconnects, callback delivery, and restart recovery.

## Run a local completion

Start a fixed-model llama.cpp server with a chat-capable GGUF already on disk. This example targets llama.cpp build 12977 and uses a text-only SmolLM2 model. [llama.cpp server documentation](https://github.com/ggml-org/llama.cpp/blob/1579b0254/tools/server/README.md)

```sh
llama-server --model ./models/SmolLM2-135M-Instruct-Q4_K_M.gguf \
  --alias tokueue-smoke --parallel 1 --host 127.0.0.1 --port 8081
```

In another terminal, run Tokueue with an existing PostgreSQL database and a role with schema migration privileges. The default `local` node already points to port 8081. `BackendModel` must match the alias passed to llama.cpp.

```sh
export ConnectionStrings__Postgres='Host=localhost;Database=tokueue;Username=tokueue;Password=YOUR_PASSWORD'
export Bootstrap__ApiKey='YOUR_HIGH_ENTROPY_BEARER_TOKEN'
export Routing__Models__local__BackendModel='tokueue-smoke'
dotnet run --project src/Tokueue.Api -- --urls http://127.0.0.1:8080
```

In a Python environment with the OpenAI client installed, use the same bearer token and request the public alias `default`. The client prints the model's response, finish reason, and token usage.

```sh
export TOKUEUE_API_KEY='YOUR_HIGH_ENTROPY_BEARER_TOKEN'
python - <<'PY'
import os
from openai import OpenAI

client = OpenAI(base_url="http://127.0.0.1:8080/v1", api_key=os.environ["TOKUEUE_API_KEY"], max_retries=0)
completion = client.chat.completions.create(
    model="default",
    messages=[{"role": "user", "content": "What is 2 + 2? Answer briefly."}],
    temperature=0,
    max_completion_tokens=16,
)
choice = completion.choices[0]
print(choice.message.content, choice.finish_reason, completion.usage)
PY
```

On first initialization, supply one high-entropy bearer token in `Bootstrap__ApiKey` or the path to a mounted secret in `Bootstrap__ApiKeyFile`. Tokueue stores its SHA-256 verifier and records that initialization took place. Keep the token for clients. Later starts can omit both bootstrap settings. Each admission checks its key in PostgreSQL. Multiple active keys can coexist and each submission records its originating key ID. Setting `"RevokedAt"` on a key row in `"ApiKeys"` rejects new requests using that key immediately, even while the router is running. The initialization record prevents a revoked bootstrap key from being seeded again. Startup applies pending migrations before accepting traffic.

## List public models

Send `GET /v1/models` with the same bearer API key used for Chat Completions. The OpenAI-shaped list contains enabled routing aliases in ordinal order, including aliases backed by capability tags. Each alias has `object: "model"`, `owned_by: "tokueue"`, and `created: 0` because aliases have no creation timestamp. The list describes configured routing aliases and stays available while a backend is offline. [OpenAI List models reference](https://developers.openai.com/api/reference/resources/models/methods/list)

## Chat Completions contract

Send `POST /v1/chat/completions` with `Authorization: Bearer …`, a JSON body, a configured `model` alias, and a nonempty `messages` array. Tokueue translates the requested alias to the configured backend model at dispatch. The response preserves the backend payload, including its `model`, choices, finish reasons and usage. Valid backend API errors retain their status and error envelope. Unreachable or invalid backends return an OpenAI-shaped `502`. Backend timeouts return `504`.

Non-streaming backend calls have a 100-second timeout from dispatch and buffer replies up to 32 MiB. [.NET timeout reference](https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.timeout?view=net-11.0)

| Request options | Behavior |
| --- | --- |
| `messages` | Accepts text, inline base64 image data in user `image_url` parts, and function tool calls and results. Image and tool inputs require eligible models with `vision` and `tool_use`, respectively. |
| `max_completion_tokens`, `max_tokens` | Sends llama.cpp's `max_tokens`. A non-null `max_completion_tokens` takes precedence. |
| `temperature`, `top_p`, `n`, `stop`, `presence_penalty`, `frequency_penalty`, `seed`, `logit_bias`, `logprobs`, `top_logprobs`, `response_format`, `reasoning_effort` | Forwards these options to llama.cpp for validation and execution. Availability depends on the backend, resident model and chat template. |
| `tools`, `tool_choice`, `parallel_tool_calls` | Forwards function tools and tool options to eligible models. |
| `stream` | Set `true` for synchronous Server-Sent Events (SSE). Omit it or use `false` or `null` for a single JSON response. |
| `stream_options.include_usage` | With `stream: true`, set this Boolean to request a final usage chunk from llama.cpp. |
| `prompt_cache_key`, `X-Oneshot` | Uses the cache key as a scheduling hint scoped to the caller and backend model. `X-Oneshot: true` discards the hint and sends llama.cpp `cache_prompt: false`, a request to skip KV cache reuse. KV retention follows llama.cpp's server policy. |

Asynchronous streaming, remote image URLs, and unsupported non-null options return `unsupported_option`. This includes audio, legacy function calling, web search, and llama.cpp-specific overrides. Errors use the OpenAI envelope. The API adds a new `X-Request-Id` to every response. See the [submission contract](ROADMAP.md#submission-contract) for other routing and attribution headers.

### Synchronous streaming

Use the OpenAI client's `stream=True` and iterate over the returned chunks. The stream can include role, text, reasoning, tool-call, finish, and usage data from the backend. The router sends each validated chunk as an SSE `data:` event and waits for slow clients through a one-chunk queue. Streaming allows 100 seconds for the backend response headers and each subsequent network read. The router accepts SSE lines and events up to 1 MiB each.

Streaming supports `n` from 1 to 128 and defaults to 1 if omitted or null. A valid backend error is preserved. If a backend starts returning chunks for an invalid `n`, the router returns a 400 for `n` before sending SSE data. Successful termination requires a finish for each requested choice.

An error before the stream opens uses the regular HTTP status and JSON error envelope. After the stream opens, the router sends a final SSE `data:` event containing the error envelope and closes the stream. A disconnect or router shutdown ends the stream and cancels the upstream call. A successful stream ends with `data: [DONE]` only after Tokueue confirms that PostgreSQL committed its terminal status. If the router cannot confirm that PostgreSQL committed that status, it sends `503 storage_unavailable` before the stream opens or an SSE `storage_unavailable` error and end of stream after it opens. Already-sent chunks remain visible.

After the backend reports completion, the router emits one terminal usage chunk when token counts are available. For llama.cpp output with usage after each finished choice, it counts shared prompt tokens once and sums completion tokens across choices. Ambiguous usage sequences are omitted.

PostgreSQL records the terminal status, execution timing and available output-token metrics. The stream and terminal usage chunk go to the connected client. Tokueue logs `FirstOutputLatency` once per attempt, from backend call start to the first meaningful generated delta. It emits the event as soon as the delta arrives, so it remains available if the client disconnects before the stream completes.

### Execution and recovery

- New submissions, fleet updates, released capacity and a periodic tick wake scheduling. Each pass ranks queued asynchronous work alongside synchronous work with a live waiter. Urgency gives recent requests a head start, and waiting longer raises priority. Equal scores follow admission order and stable IDs. Tokueue reserves each selected submission in memory and leaves it queued during model preparation. It confirms the durable `Dispatching` state before sending inference and releases machine capacity when inference ends. Dispatch logs include queue wait and inference duration alongside the request, submission, router instance and attempt IDs.
- For a synchronous request, disconnecting releases the waiter and propagates cancellation to any active backend HTTP call. PostgreSQL records the abandonment when available. A late outcome cannot reopen an abandoned submission. If Tokueue cannot confirm the terminal status write, the connected client receives `503 storage_unavailable` or a terminal SSE error and can submit a new request. When storage returns, Tokueue closes out any still-open submission from that call.
- With `X-Async: true` and an approved `X-CallbackUrl`, the API commits the submission and callback destination and returns `201 Created` with `{"submission_id":"…"}`. The client can leave after acceptance. Tokueue atomically stores the outcome and makes the original callback delivery pending. After an outage, the running router preserves the committed outcome or queues a `storage_unavailable` error if it discarded an uncommitted result. The callback worker sends that stored outcome.
- On startup, queued asynchronous submissions resume and unfinished synchronous submissions are abandoned. The llama.cpp adapter cannot look up a result for an asynchronous submission left `Dispatching`. By default Tokueue records `execution_interrupted` for that submission and makes its original callback pending. This also covers legacy `Dispatching` submissions recorded before model preparation. Committed outcomes remain available for delivery.
- Set `Routing:AsyncExecution:MaxInterruptedRetries` above its default of `0` to allow retries of ambiguous asynchronous attempts. This can repeat inference after a restart. Tokueue stores the number of retries used on the submission, including the backfilled history from earlier versions, and increments it atomically when requeueing. Once the limit is reached, it records `execution_interrupted` and makes the original callback pending. File defaults, environment and persisted routing overrides use the usual precedence.

## Callback destinations

The default callback allowlist is empty. Configure each trusted recipient as an exact absolute HTTP or HTTPS URL with one or more allowed IP networks. The scheme, hostname spelling, port, path, and query in `X-CallbackUrl` must match the configured string. User information and fragments are disallowed. For example, configure an HTTPS recipient reachable at a private address.

```sh
export Callbacks__Destinations__home__Url='https://receiver.home.arpa:8443/tokueue/results'
export Callbacks__Destinations__home__Addresses='192.168.10.20/32'
```

`Callbacks:Destinations:<id>:Addresses` is a comma-separated list of IPv4 or IPv6 CIDRs. Use an address and prefix length, such as `192.168.10.0/24` or `fd31::/64`. The prefix authorizes the whole subnet, even when the supplied address contains host bits. A bare IP is shorthand for a single-address prefix (`/32` or `/128`). A literal-IP URL must be within an allowed network. For a hostname, the transport resolves it on each delivery attempt, connects directly to an approved result, and keeps the configured hostname for HTTP and HTTPS certificate validation. This applies to single-address prefixes too. IPv4-mapped DNS results are evaluated as IPv4. Use narrow networks and configure only recipients authorized to receive full inference results. Broad prefixes, including an explicit `/0`, authorize DNS results throughout the listed networks.

The same policy is checked before each callback POST, including for previously queued destinations. Disable a recipient with `Callbacks:Destinations:<id>:Enabled=false`. Configuration follows file defaults, environment or command-line settings, then values in `"RoutingOverrides"`. Restart Tokueue to activate changes. `Callbacks:TimeoutMs` defaults to 10000 and accepts 1–60000 milliseconds to resolve the hostname, connect, upload the POST, and receive response headers. Callback POSTs carry the stored result and stable `X-Tokueue-Submission-Id` and `X-Tokueue-Delivery-Id` headers. The transport returns redirect status to the delivery worker and disables proxies, cookies and inbound authorization and trace forwarding. Tokueue omits callback URLs and payloads from application logs.

### Callback delivery

The worker POSTs the stored success payload or OpenAI error envelope as `application/json`. A `2xx` response acknowledges receipt. A connection failure, timeout, `408`, `429`, or `5xx` schedules another attempt. Other responses, including redirects, and destinations denied by policy end the delivery. Delays double from `InitialBackoffMs` after the first failed attempt and stop increasing at `MaxBackoffMs`. PostgreSQL stores the next due time and the worker polls for due rows. A slow destination occupies one worker slot while other configured URLs can use the remaining slots.

Provide the following settings under `Callbacks:Delivery` using the same configuration precedence as callback destinations.

| Setting | Default | Meaning |
| --- | ---: | --- |
| `MaxAttempts` | 8 | Total claims per delivery, including an attempt interrupted by shutdown. |
| `MaxConcurrentReceivers` | 4 | Maximum concurrent attempts, with one active attempt per configured URL. |
| `PollIntervalMs` | 250 | Poll interval for due deliveries and storage retries. |
| `InitialBackoffMs` | 1000 | Delay after the first transient failure. |
| `MaxBackoffMs` | 60000 | Maximum retry delay. |

Use `X-Tokueue-Delivery-Id` as the receiver's deduplication key and acknowledge repeated deliveries after recording the result durably. A lost acknowledgment can repeat a POST with the same IDs and body. If Tokueue receives an acknowledgment while PostgreSQL is unavailable, the running process retries the completion write with that acknowledgment. After a restart, a delivery whose acknowledgment was never committed is retried when attempts remain. An interrupted final attempt becomes exhausted because the receiver may already have accepted it. Callback attempts only use the stored inference result.

`"CallbackDeliveries"` retains the last failure, attempt count, last attempt time, next due time and terminal completion time. Each attempt is logged with its submission and delivery IDs and result. Operators can use those IDs to inspect retries even after a later attempt succeeds.

## Request and dispatch telemetry

Start with the response's `X-Request-Id`. Admission logs associate it with the submission, accepting router instance and callback delivery ID, when present. Dispatch logs add the attempt ID, executing router instance, requested alias, resolved node and model, capabilities, outcome and token counts reported by the backend. Callback logs carry the same request, submission and delivery IDs across attempts and restarts. The sending router and callback attempt number identify each POST.

Attempt details live in memory during dispatch. Historical node choices and timings are available for as long as their logs are retained. The milestone 6 upgrade backfills interrupted retry counts and drops the former `DispatchAttempts` table.

The request log measures total caller time through the response, including queueing and streaming writes. Its `HttpOutcome` records disconnects, shutdowns and stream failures independently of the HTTP status. Admission, queue wait, candidate ranking, allocation, model preparation, backend inference and first generated output have separate measurements. `ScanRankingDuration` and `ScanAllocationDuration` measure ranking and allocation across all candidates in a scan. Selections made in that scan share those durations. Structured durations are `TimeSpan` values. The JSON console represents them as strings such as `"00:00:00.1250000"`. Callback send time measures the HTTP attempt, while storage retry delays and the backoff for another POST are logged separately.

`InboundPayloadBytes` measures the admitted UTF-8 JSON object. `ForwardedPayloadBytes` is the content length sent to the backend after option filtering and model translation. The backend send and residency operation logs use structured dispatch scopes. A shared load carries the scope of the attempt that started it, while each waiting attempt reports its own model preparation time. Enable JSON console scopes to include these fields when tracing a request.

```sh
export Logging__Console__FormatterName=json
export Logging__Console__FormatterOptions__IncludeScopes=true
```

Routine telemetry uses known API routes and operation names. It excludes credentials, raw prompt and response text, cache keys, recipient URLs, and request or backend query strings.

## Submission retention

Retention is disabled by default. When enabled, the worker purges one batch per interval, starting after the first interval. It selects the oldest eligible submissions first, ordered by execution completion time and then ID. Each batch removes its submission rows, any async request and response data, and callback delivery records in one PostgreSQL statement. A storage error is retried at the next interval.

Synchronous submissions become eligible after their successful, failed, or abandoned execution has aged past the configured retention period. An asynchronous submission becomes eligible only after both execution and callback delivery have reached the applicable age. Delivered callbacks use `FulfilledDays`, and exhausted callbacks use `ExhaustedDays` so operators have time to inspect failures. Queued and dispatching submissions, pending or delivering callbacks, and scheduled retries are preserved.

Set these fields in `Retention`. Precedence is file defaults, environment or command-line settings, then values in `"RoutingOverrides"`. For example, set `Retention__Enabled=true` in the environment. Restart Tokueue to activate changes.

| Setting | Default | Meaning |
| --- | ---: | --- |
| `Enabled` | `false` | Activates periodic deletion. |
| `FulfilledDays` | 7 | Age in days for terminal synchronous submissions and delivered asynchronous results, from 1 to 3650. |
| `ExhaustedDays` | 30 | Age in days for asynchronous results with exhausted callbacks, from 1 to 3650. |
| `BatchSize` | 500 | Maximum number of submissions deleted per interval, from 1 to 5000. |
| `PollIntervalSeconds` | 3600 | Seconds between purge opportunities, from 1 to 86400. |

## Routing configuration

Tokueue validates the effective routing configuration on startup. File defaults come first, followed by ASP.NET runtime configuration (environment variables and command-line overrides), then persisted values from `"RoutingOverrides"`. Unknown routing fields and malformed setting structures prevent startup across all three layers, including inside disabled groups. A disabled group can be staged without valid membership. The PostgreSQL connection and bootstrap settings come directly from ASP.NET configuration. Restart the router to activate changed settings.

`Routing:Nodes:<id>:BaseUrl` takes an absolute HTTP or HTTPS server URL without credentials or a fragment. Tokueue appends `/v1/chat/completions` to its path. `Routing:Models:<id>` accepts `BackendModel`, `Nodes` and optional `Capabilities`. Use a llama.cpp inventory ID or exact alias for `BackendModel`. `Routing:Groups:<alias>` accepts exactly one of `Models` for explicit membership and `CapabilityTags` to select models that have all the listed tags. Each list uses comma-separated values. An override replaces the entire list, and an empty value clears it. Node and model IDs and aliases are case-insensitive. Backend model names and capability tags retain their original case.

A synchronous request with no configured node and model that satisfy the group, required capabilities and configured input limits returns `model_not_eligible` at admission. A fresh fixed-machine model mismatch or insufficient hard context at every eligible pair also returns that error. If a submission becomes incompatible after admission, including when a queued asynchronous job's group is removed, Tokueue records the failure before replying. For async work, it also saves the error body for the callback. At dispatch, the scheduler considers every eligible node and model together. An eligible `X-SpecificModel` and cache affinity improve a candidate's rank. The affinity hint is scoped to the caller's key, concrete model and `prompt_cache_key`. Tokueue remembers the last successful cacheable request per node and model in memory, and `X-Oneshot` skips that hint. The inference server controls actual KV retention.

Tokueue polls each llama.cpp machine for its mode, models, residency, slots and context. `Routing:Observation` accepts `PollIntervalMs` (2000), `ProbeTimeoutMs` (1500) and `MaxConcurrentProbes` (4). Each machine has an independent schedule and deadline. Busy, offline and stale choices wait for a usable observation while the client remains connected. Disconnect or router shutdown ends that wait. The scheduler reserves each selected submission in memory before preparing its model. A target blocked by the fleet observation can compete again as soon as the observation makes it runnable. Other temporary deferrals apply to the submission’s node and model pair for one second. Another eligible pair can serve the submission in the meantime. These short deferrals expire in memory and are cleared on restart. The scheduler releases machine capacity when inference ends and keeps the submission reserved until its outcome is decided. Router-mode inference disables implicit model loading.

- Nodes accept `MaxSlots` and optional `MemoryBudgetMiB`. The default is one slot per physical endpoint. Increase `MaxSlots` alongside llama.cpp's parallel slot count to allow multiple calls on one machine. Aliases for the same normalized endpoint share capacity and use the smallest configured limits. llama.cpp reports busy counts without request ownership, so Tokueue counts those slots alongside its reservations and can leave some slots idle while existing calls are visible in both.
- Models accept optional `EstimatedMemoryMiB`, `ContextTokens`, `MaxInputBytes` and `EstimatedLoadTimeMs`. Tokueue compares configured memory estimates with the budget and ranks estimated memory pressure when the estimates cover all occupied models. These values are operator estimates. Slot and context measurements come from llama.cpp.
- `MaxInputBytes` limits the full UTF-8 JSON, including inline image data. Explicit positive completion limits must leave room for a prompt in the smaller of the configured and observed per-slot contexts. Ranking estimates prompt size using one token per four UTF-8 text bytes plus chat overhead, excluding image base64. The backend performs exact tokenization and vision processing.
- The dispatcher logs ranking components and uses the live waiter’s payload for synchronous dispatch. It reads a selected asynchronous payload from PostgreSQL after reserving the submission in memory. A model losing residency invalidates its cache affinity. A recent measured load time takes precedence over the configured `EstimatedLoadTimeMs` for cold candidates. Load and unload timings are logged separately from inference duration.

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

### llama.cpp machine observations

The machine client targets llama.cpp build 12977. It discovers fixed-model and router servers through `/props` and `/models`, then observes loaded children through `/slots`. Router child probes disable autoload. Disabled or incomplete slot data leaves the busy count unknown. Sleeping children supply context and slot limits through `/props` and wake on a chat request. Frequent slot probes on an awake child can delay its idle sleep. [llama.cpp server documentation](https://github.com/ggml-org/llama.cpp/blob/1579b0254/tools/server/README.md)

To try two-node routing, start a second fixed-model server using the same alias as the [local example](#run-a-local-completion) and a different port, such as 8082. Set the following variables before starting Tokueue and send two completions to `default` while both machines are idle. Dispatch logs show which node executed each request.

```sh
export Routing__Nodes__second__BaseUrl=http://127.0.0.1:8082
export Routing__Models__local__Nodes=local,second
```

### Managed llama.cpp router example

Put two chat-capable GGUFs on disk and register them in a llama.cpp preset file named `models.ini`. Replace the paths with your files.

```ini
[alpha]
model = /absolute/path/to/alpha.gguf

[beta]
model = /absolute/path/to/beta.gguf
```

Dedicate the router's inference traffic and model controls to Tokueue and keep every running model visible in its inventory.

```sh
llama-server --models-preset ./models.ini --models-max 1 --no-models-autoload \
  --models-memory-margin 0 --offline --slots --parallel 1 --host 127.0.0.1 --port 8081
```

Use the PostgreSQL and bootstrap settings from [Run a local completion](#run-a-local-completion). This example uses a 1 GiB budget and two 512 MiB model estimates. Set the estimates and budget for your machine and models.

```sh
export Routing__Nodes__local__MemoryBudgetMiB=1024
export Routing__Models__local__BackendModel=alpha
export Routing__Models__local__EstimatedMemoryMiB=512
export Routing__Models__beta__BackendModel=beta
export Routing__Models__beta__Nodes=local
export Routing__Models__beta__EstimatedMemoryMiB=512
export Routing__Groups__second__Models=beta
dotnet run --project src/Tokueue.Api -- --urls http://127.0.0.1:8080
```

Run the OpenAI client example with `model="default"` and then with `model="second"` to exercise a model swap. Tokueue holds an in-memory reservation during model control calls and confirms the durable dispatch marker before sending inference. It uses the instance limit and configured estimates to plan loading. Waiters preparing the same backend model share its load and memory reservation, including when they use different aliases. Tokueue confirms idle slots or sleeping status before unloading and reserves models used by admitted dispatches until inference ends. Missing busy counts block eviction of awake models. With a memory budget, unknown occupied memory defers cold loading until a new observation can establish capacity.

Models stay resident when the queue drains. After 15 minutes of inactivity on a physical router, Tokueue ranks its models by dispatch count over the last 24 hours, using the latest dispatch to break ties. It combines aliases for the same backend model and preloads the highest-ranked models that fit. It keeps existing models whenever the preferred set fits alongside them and checks again after another idle interval. Set `Routing:Residency:IdleCheckIntervalMs` to change the interval. Keep llama.cpp's `--sleep-idle-seconds` disabled if models should stay in memory between requests.

`Routing:Residency` accepts `PreparationTimeoutMs` (60000), `PollIntervalMs` (250), and `LoadSampleMaxAgeMs` (1800000). A control result with uncertain effect blocks new cold loads for up to another preparation window, pending a fresh inventory observation. A verified model-load failure returns `502 model_preparation_failed`. Capacity contention or a policy denial during preparation defers the attempt and lets another eligible pair serve the request. A cold model already blocked by the download policy stays out of dispatch selection and cannot trigger an eviction.

Router inventories can include a child preset and template for each model. The machine client caps each buffered catalog, properties, slot, or control reply at 32 MiB before parsing JSON, including chunked replies. An oversized reply makes the probe unavailable.

`Routing:Downloads:Enabled` defaults to `false`. Start a managed router serving GGUFs already on disk with `--offline` so its effective child presets advertise offline mode. For example, `llama-server --host 127.0.0.1 --port 8081 --models-dir /srv/ggufs --models-max 1 --no-models-autoload --models-memory-margin 0 --offline --slots`. Leave Docker Hub model configuration out of the router command, presets, inherited `LLAMA_ARG_DOCKER_REPO`, and llama.cpp system config. On this build the Docker Hub resolver can contact the network before the offline download check. If the machine itself must have no network egress for model downloads, enforce that at the llama.cpp host or container.

Setting `Routing__Downloads__Enabled=true` or persisting `Routing:Downloads:Enabled=true` allows an explicit Tokueue load of an already registered model whose llama.cpp preset can fetch files. Chat requests disable llama.cpp autoload in either mode. Inventory may still report downloads started externally. Tokueue has no endpoint for adding models to the llama.cpp catalog or starting its standalone downloads. [Pinned llama.cpp model loading source](https://github.com/ggml-org/llama.cpp/blob/1579b0254/common/arg.cpp)

## Container

CI builds and tests pull requests. A passing build on `main` publishes `ghcr.io/asmnh/tokueue` with `latest` and `sha-<full-commit>` tags. To smoke-test the current checkout, build a local image as shown below. The container listens on port 8080. Server dependency notices ship in `/app/THIRD-PARTY-NOTICES.txt`. The built dashboard serves its bundled dependency notices at `/status/THIRD-PARTY-NOTICES.txt`.

Use PostgreSQL and llama.cpp hostnames reachable from the container, such as service names on a shared Docker network or LAN hostnames. Start llama.cpp with the same fixed model and alias as in the local example, and bind it to an interface reachable from the container. For a fresh database, supply the bootstrap key or mount a readable secret and point `Bootstrap__ApiKeyFile` at its path inside the container. Replace the example hostnames and credentials before running the commands.

```sh
export ConnectionStrings__Postgres='Host=postgres.lan;Database=tokueue;Username=tokueue;Password=YOUR_PASSWORD'
export Bootstrap__ApiKey='YOUR_HIGH_ENTROPY_BEARER_TOKEN'
export Routing__Nodes__local__BaseUrl='http://llama.lan:8081'
export Routing__Models__local__BackendModel='tokueue-smoke'
docker build -t tokueue:dev .
docker run --rm -p 127.0.0.1:8080:8080 \
  -e ConnectionStrings__Postgres -e Bootstrap__ApiKey \
  -e Routing__Nodes__local__BaseUrl -e Routing__Models__local__BackendModel tokueue:dev
```

Use the same OpenAI client command in [Run a local completion](#run-a-local-completion).

## Public fleet status

Open `/status` for live routing, queue waits, source cohorts, and fleet performance. The page and all `GET /api/status/v1` endpoints are anonymous. They expose operating measurements and display labels. Chat completions and the inference catalog continue to use their existing authentication.

`Status:TimeZone` defaults to `UTC`. Set `Status__TimeZone` at startup to an IANA time zone such as `Europe/Warsaw`, or persist `Status:TimeZone` in `RoutingOverrides` to take precedence on the next startup. Startup applies the status migration before serving requests.

| GET path | Query filters | Response |
| --- | --- | --- |
| `/health` | None | Router readiness, database availability, last successful scheduler scan, and fleet observation age, freshness, and availability. Router readiness depends on the database and scheduler. Individually unavailable rigs can leave the fleet degraded while the router remains ready. |
| `/live` | None | Headline counts, callback backlog, active sources, configured model groups, rigs and slots, and complete `{source, rig, model, phase, count}` tuples. A `queued` tuple has null rig and model and ends at the router. A preparing assignment contributes to queue depth once. Counts include preparing and running assignments separately. |
| `/running` | Exact display labels `source`, `rig`, `model`. `limit` defaults to 100 and accepts 1–200. | Active preparation and execution rows in admission order, with timing, demand estimates and `truncated`. Apply both rig and model to select a rig-specific destination. The current backend provides no verified incremental token count or live output rate. Those fields are null. Streaming first-token latency is measured at the first output-bearing frame. |
| `/queue` | `modelGroup` from `/live`, `mode=sync\|async`. Omit either for all values. | Depth, oldest age, and recent p50 and p90 across dispatches measured in the previous 24 hours. Forecasts give a timestamp, eligible physical rig count, and seconds or an unavailable reason for each latency class. |
| `/history` | `period=last24Hours\|today\|week\|month\|allTime`. Default `last24Hours`. | Admission buckets, source totals and shares, cohort outcomes, lifetime volume for `allTime`, and collection coverage. Buckets use inclusive starts and exclusive ends. |
| `/models` | Same `period` values and default as history. | Assignment-cohort performance for model totals, rig totals, and individual model/rig pairs. Also returns fleet-wide trend buckets and earliest measured timestamps per metric. Event-time sampling applies to cold loads and rig slots. |

Live views poll every two seconds and keep the last successful snapshot visible with its age during outages. History and performance refresh at bucket boundaries. The API returns timestamps as ISO 8601 instants and times or durations in seconds. Null means unknown or inapplicable. A storage outage returns a structured `/health` response and HTTP 503 from data endpoints when they depend on PostgreSQL. Unsupported filters return HTTP 400.

### Dashboard development

The dashboard source is in `src/Tokueue.Status.Web`. Vue single-file components render the dashboard. The Pinia store owns API snapshots, shared filters, request cancellation, and polling. The Vue app uses the existing public status endpoints.

Install Node.js 24 LTS or newer for local builds. `dotnet build` and `dotnet publish` restore the locked npm dependencies and build the dashboard automatically. The Dockerfile builds the dashboard in a temporary Node stage, publishes with the .NET SDK, and packages the compiled assets in the Kestrel runtime image.

For frontend hot reload, run the API with the database and bootstrap configuration above. The Vite development server proxies status API requests to the local Kestrel instance.

```sh
dotnet run --project src/Tokueue.Api --no-launch-profile --urls http://127.0.0.1:5080
```

In a second terminal, start Vite and open `/status/` on the address it prints. Set `TOKUEUE_STATUS_API_ORIGIN` before starting Vite if Kestrel uses a different address.

```sh
npm ci --prefix src/Tokueue.Status.Web
npm run dev --prefix src/Tokueue.Status.Web
```

Run the dashboard unit tests with `npm test --prefix src/Tokueue.Status.Web`.

### Queue forecast

Wait measures admission to inference dispatch, including model preparation. The estimate projects the current queue with a new request of the selected latency class and group, without assuming request-specific prompt size, capabilities, preferences, or cache affinity for that new request. An unfiltered arrival considers all enabled groups. Mode narrows the reported cohort. Both modes compete for the same resources. Existing queued work keeps its actual eligibility and scheduler score inputs.

The projection runs the scheduler ranking and allocator against a private copy of reservations and unexpired observations. It uses recent measured execution and load times, models outstanding preparations, and accounts for reported occupied slots on eligible machines. It forecasts up to six hours over at most 256 eligible queue entries. New arrivals, changes in rig state, and variable execution lengths can change the result. Unavailable reasons are `stale_observations`, `no_healthy_eligible_rig`, `insufficient_timing_data`, `scheduler_stale`, `forecast_limit`, and `capacity_unavailable`.

### History and measurements

- The rolling view has 288 consecutive five-minute slots aligned to UTC, with the current slot clipped at the observation time. At an exact boundary it returns the last 288 completed slots. Today starts at local midnight with 15-minute slots, the current week starts Monday at local midnight with hourly slots, the current month uses calendar days, and all time uses calendar months. Repeated local times have distinct UTC boundaries. Each response supplies the actual boundaries, a current-bucket partial flag, and complete, partial, or missing coverage. A fully covered zero is known zero traffic.
- Submissions keep their existing `X-SourceSystem`, User-Agent, and `unknown` fallback for attribution. Public labels keep short, simple explicit source identifiers. Unstructured labels and User-Agent fallbacks use stable opaque display labels. Backfill can verify the retained submission time, attributed source and outcome, with opaque labels for legacy sources whose provenance is unknown. The history returns the 24 largest sources by volume plus a reconciled `Other sources` series for the rest. The live API limits unassigned source breakdown to the largest 128 plus `Other sources`, preserving all assigned route tuples.
- Cohort outcomes describe the current state of each admitted request. Queued and dispatching remain open. Retries preserve the original admission and its bucket. PostgreSQL keeps admissions and compact per-attempt assignments and measurements after submission retention. For interrupted or abandoned executions, a confirmed assignment can survive with unknown timing and tokens. Backfill covers only data established by retained submissions.
- Median per-request decode speed uses backend-reported generated tokens divided by backend decode time for unambiguous single-choice timings. Aggregate throughput divides trusted completion tokens by the union of measured dispatch-to-finish intervals, counting overlaps once and excluding unmeasured intervals. Queue, first-token, and execution p50 and p95 use individual eligible measurements. Measurement coverage is the count of usable samples divided by assignments in the selected cohort. Result persistence and callback delivery occur outside measured inference duration. [Pinned llama.cpp timing fields](https://github.com/ggml-org/llama.cpp/blob/1579b0254/tools/server/README.md#timings-and-context-usage)
- Cold-load count and duration cover verified Tokueue-managed loads, counting a shared preparation once. Rig utilization divides observed busy slots by observed slot capacity across known minute samples. Coverage shows known samples over elapsed collection minutes. Unmeasured occupancy and old unavailable samples leave gaps. Multiple configured rig aliases of one physical endpoint share its capacity.
