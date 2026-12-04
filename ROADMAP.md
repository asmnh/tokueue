# Tokueue development roadmap

The first usable release should let an OpenAI client submit a chat completion to a model group, wait while Tokueue finds eligible hardware, and receive the backend result. A caller that opts into asynchronous execution should be able to disconnect after acceptance and receive the result by callback, even across a router restart.

Milestones 1 through 3 are implemented. Tokueue admits requests durably in PostgreSQL, runs non-streaming synchronous completions, and schedules across llama.cpp machines with managed model residency. Milestone 4 adds asynchronous inference and callback delivery. [Current contract and setup](README.md#chat-completions-contract)

## Submission contract

Start with `POST /v1/chat/completions`. Preserve the supported OpenAI request fields, response shape, usage, finish reasons and error envelope. Translate the requested alias into the backend model only at dispatch. Document which fields and endpoints work at each milestone. Return an explicit unsupported-option error for features such as streaming until their milestone lands.

| Input | Planned behavior |
| --- | --- |
| `Authorization: Bearer …` | Authenticate every inference request against PostgreSQL. All valid keys see the same models and scheduling policy. Keep key format open. |
| Body `model` | Public group identifier. A group can name concrete models explicitly or select models by capability tags. For example, a configured `vision` group can select any model tagged `vision`. Resolve group membership before considering preferences. |
| `X-SpecificModel` | Prefer this concrete model when eligible and accessible. Allow fallback within the requested group. |
| `X-ExpectedLatency` | Accept exactly five classes in descending urgency, `immediate`, `conversation`, `reactive_job`, `background`, and `batch`. Default to `conversation` when omitted. Milestone 3 uses these classes for scheduling priority. |
| `X-Oneshot` | Boolean, default false. When true, discard the affinity hint and request that the adapter skip KV cache reuse and avoid retaining KV where supported. The model may stay loaded for other requests. Milestone 2 sends llama.cpp `cache_prompt: false` to skip reuse. |
| Body `prompt_cache_key` | Record the standard OpenAI cache hint. Milestone 3 uses it for affinity scoped to the caller and compatible model, and treats a miss as a normal request. `X-Oneshot` takes precedence. Omit `X-CacheId` for this contract. |
| `X-Capabilities` | Comma-separated required tags such as `vision,tool_use`. Trim and deduplicate. A candidate must satisfy **all** tags and the capabilities implied by the supported payload features. |
| `X-SourceSystem` | Record the supplied source ID, falling back to `User-Agent` when absent or blank. Record an unknown source if both are absent. Use it for attribution only. |
| `X-Async`, `X-CallbackUrl` | Default to synchronous execution. With `X-Async: true`, require an exact configured callback URL with approved destination addresses. Return `201 Created` with `{"submission_id":"…"}` only after the submission and destination commit. Reject invalid or unconfigured destinations before creating work. Milestone 4 adds asynchronous execution and delivery. |

OpenAI defines `prompt_cache_key` as a cache optimization hint. It fits the scheduling use case. An opaque, router-issued handle that restores a particular backend KV slot would be a separate feature with its own lifetime and ownership rules. Each request still carries the context required for a cold run. [OpenAI Chat Completions reference](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create)

Generate a request ID in middleware and return it in `X-Request-Id`, including on errors. Generate a separate router instance ID for each process start. Persist both on each admitted submission, alongside its stable submission ID, mode, originating key identifier, validated routing metadata and the request needed for execution. Keep the accepting instance ID immutable. Record the executing instance on each dispatch attempt.

## Milestones

### 1. Admit requests and recover durable state

Add the first domain migration in `Data.Postgres`. Represent submission execution, dispatch attempts and callback delivery as distinct lifecycles. A completed inference can still have a pending callback. Keep queue membership, outcomes and retry decisions in PostgreSQL. In-memory waiters, node observations and wake-up signals can be rebuilt.

Load node, model and alias defaults from configuration files. Define precedence for mutable settings as file defaults, then runtime configuration, then persisted overrides. Validate an effective configuration before activating it. Read the database connection and bootstrap credential before applying database overrides. Support the initial API key through a Docker environment variable or mounted secret file. Seed its verifier on first initialization, avoid storing or logging the raw key, and ensure subsequent starts cannot silently recreate a revoked key.

**Acceptance.** Against real PostgreSQL, a valid key can submit and an invalid key gets `401` without creating a row. A malformed header or unknown group returns a client error. Repeated startup preserves the bootstrap and configuration state. On startup, before dispatch resumes, mark every outstanding synchronous submission from an earlier instance abandoned. Preserve queued asynchronous work and stored results awaiting delivery.

### 2. Complete one synchronous request on llama.cpp

The `InferenceClient` contract and `LlamaCppInference` adapter exchange non-streaming OpenAI Chat Completions. The singleton scheduler selects a configured eligible model and node and runs one synchronous dispatch at a time in admission order. It registers the waiter before the submission commit, wakes after commit, and commits the attempt before calling the backend. The HTTP handler releases its database context before waiting. The scheduler commits the result before signaling the waiter, and retries transient database writes using the same attempt and result.

On disconnect, Tokueue releases the waiter, propagates cancellation to any active backend call, and schedules durable abandonment. During a PostgreSQL outage, a disconnected request can remain queued in storage until abandonment commits. The dispatcher checks the live waiter before claiming queued work, and late results cannot reopen the abandoned submission. A restart interrupts any unfinished synchronous attempts and abandons their submissions before accepting traffic. Asynchronous admissions remain queued durably for milestone 4.

**Acceptance.** Run the [local completion smoke test](README.md#run-a-local-completion) to receive a real llama.cpp response through Tokueue with a standard Chat Completions client. The automated integration suite uses a deterministic backend and real PostgreSQL to exercise immediate completion, backend failure, disconnects before and during dispatch, and restart during an active call. Dispatch logs record queue wait and inference duration.

### 3. Schedule across machines and manage model residency

The scheduler ranks eligible node and model pairs using live observations, reserves slots and model memory across physical machines, and runs synchronous inference concurrently where capacity permits. It distinguishes definitive incompatibility from temporary unavailability. Managed llama.cpp routers share cold loads and evict idle models when necessary. Asynchronous admissions remain staged for milestone 4. [Routing and managed router setup](README.md#routing-configuration)

1. **Wake and observe.** Wake on committed submission, inference completion, and changes to node availability. Add a periodic tick for recovery and aging. Coalesce triggers into one scheduling loop. A trigger arriving during a scan must cause another pass. Take a consistent snapshot of open submissions, configured candidates, current node observations and in-flight reservations. Scan every outstanding submission, with only queued work eligible for a new attempt.
2. **Filter.** Enumerate eligible `(submission, node, model)` triples. Apply group membership, required capabilities, supported input/context size, model availability, node health and resource feasibility. Separate an impossible request from a temporarily busy or offline fleet. The latter stays queued under a documented wait/expiry policy.
3. **Score.** Rank feasible triples using latency class, queue age, concrete model preference, cache affinity, residency, estimated model-load cost, available slots and observed memory pressure. Give equivalent scores a deterministic tie-breaker using admission order and stable IDs. Keep key identity and source system out of scoring. Record enough detail to explain the choice.
4. **Allocate.** Walk the sorted triples, reserve capacity and remove other choices for each claimed submission. Recheck each next candidate against the remaining capacity, including memory reserved for a model load. Continue until no feasible pair fits. Conditionally move each selected submission from queued to dispatching and persist its attempt before external I/O. Run inference outside the scheduling loop. Release reservations and wake the scheduler on success, failure and cancellation.
5. **Manage the machine.** Give each configured machine a client that tracks loaded and loading models, busy slots, free memory or pressure estimates, and observation time. Coordinate unloading an idle model, loading the selected model, verifying readiness, then running inference. Share concurrent loads of the same model. Keep active models resident until their last dispatch releases them. Refresh after failures or external state changes. Use conservative configured limits where metrics are unavailable.

Target a documented llama.cpp server build and operating mode for integration. Its router mode exposes model load/unload operations. A fixed-model server can advertise only its resident model. Probe supported operations and distinguish measured memory from estimates before relying on either for admission. [llama.cpp server documentation](https://github.com/ggml-org/llama.cpp/blob/master/tools/server/README.md)

**Hard tests.** An ineligible preferred model never wins. Two wake-ups cannot dispatch one submission twice. Two candidates that fit individually cannot consume the same last slot or memory budget. Loading a model cannot evict one in use. A failed load frees its reservation, and other eligible work proceeds.

**Soft tests.** Use a controlled clock and compare choices with all unrelated inputs held equal. Immediate outranks batch at equal age. A resident eligible model beats an otherwise equivalent cold load. A cache-affine node wins for a follow-up and loses that advantage for a oneshot. A preferred eligible model wins a tie. As queue age grows, an older batch request eventually wins under sustained comparable arrivals. Assert orderings and eventual service so scoring weights can evolve.

### 4. Deliver asynchronous results across restarts

Validate callback destinations at admission and delivery. Support configured homelab recipients and prevent arbitrary forwarding into management or metadata services. Define allowed schemes and destinations, connection timeouts and redirect handling. Keep the inbound API credential out of outbound calls.

Commit the terminal inference outcome and pending delivery together. A delivery worker reads due rows from PostgreSQL, POSTs the stored OpenAI success or error body, includes stable submission and delivery IDs, and records the outcome. Treat a successful HTTP acknowledgment as delivered. Retry transient failures with bounded backoff and retain a terminal delivery failure after the configured limit. Delivery is at least once. A receiver can deduplicate by delivery ID if its acknowledgment is lost.

Handle the crash window between recording dispatch intent and receiving a backend reply. Reconcile an interrupted async attempt when the backend supports it. If execution is uncertain and cannot be reconciled, persist an explicit interrupted outcome and deliver that error by default. Retry inference only when the earlier attempt is known not to have run or an explicit retry policy permits duplicate computation. Retrying callback delivery always reuses the stored outcome.

**Acceptance.** A caller receives a durable ID from `201` and can disconnect immediately. Restart tests interrupt the router while queued, during inference, after persisting the result and after the callback receiver accepts a POST. Verify recovery, stable callback IDs, both success and error delivery, and zero redispatches caused by delivery failures.

### 5. Finish compatibility, telemetry and retention

Add synchronous Chat Completions streaming with OpenAI-compatible SSE chunks, first-token timing, cancellation and terminal framing. Before the stream opens, use the normal HTTP error envelope. Define how a backend failure terminates an already-open stream. Keep asynchronous callbacks as one complete response and reject `stream: true` with async mode. Add authenticated `GET /v1/models` for public aliases. Scope additional OpenAI endpoints separately against real client needs.

Build telemetry into each milestone. Correlate request, submission, router instance, dispatch attempt and callback delivery IDs. Record what was sent using endpoint, requested alias, resolved node and model, capabilities, payload size, token counts when available and outcome. Measure admission, queue wait, scheduling, model loading/unloading, inference, time to first token, total caller latency and callback attempts separately. Keep request bodies required for execution under the submission's retention policy. Exclude credentials and raw prompt or response text from routine telemetry.

Add a periodic, batched purge of fulfilled submissions and stored asynchronous responses. Ship it **disabled by default**. When enabled, apply a configurable retention interval after terminal execution and delivery. Preserve queued, active and retryable records. Define retention for exhausted callback attempts so operators can inspect the failure.

**Acceptance.** A streaming-capable client consumes a real response and disconnecting releases resources. Trace one synchronous call and one retried callback end to end. A slow callback increases delivery latency without changing recorded inference time. With purge disabled, old rows survive. With purge enabled, only eligible terminal data expires.

## Delivery order and future work

Milestone 4 is next, followed by streaming, telemetry and retention work in milestone 5. Apply the repository's TDD and full unit coverage requirements throughout, with PostgreSQL Testcontainers for persistence and restart tests. Keep real-model smoke tests separate from routine PR CI so contributors can run the suite without inference hardware.

Future operational endpoints and a dashboard can expose queue age, node health and residency, dispatch history and callback backlog from the same recorded state. Their API and UI design are deferred.

Encrypt stored LLM requests and results at rest as future work beyond the numbered milestones.

Evaluate moving all dispatch tracking into process memory as future work beyond the numbered milestones.
