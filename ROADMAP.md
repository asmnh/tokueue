# Tokueue development roadmap

The first usable release should let an OpenAI client submit a chat completion to a model group, wait while Tokueue finds eligible hardware, and receive the backend result. A caller that opts into asynchronous execution should be able to disconnect after acceptance and receive the result by callback, even across a router restart.

The .NET solution, container image and CI are in place. Milestone 1 implements request admission, PostgreSQL migrations at startup, and durable recovery. Milestone 2 is next and will complete one non-streaming chat completion through a configured model alias and one llama.cpp machine. Keep that path working while adding routing choices and delivery modes.

## Submission contract

Start with `POST /v1/chat/completions`. Preserve the supported OpenAI request fields, response shape, usage, finish reasons and error envelope. Translate the requested alias into the backend model only at dispatch. Document which fields and endpoints work at each milestone. Return an explicit unsupported-option error for features such as streaming until their milestone lands.

| Input | Planned behavior |
| --- | --- |
| `Authorization: Bearer …` | Authenticate every inference request against PostgreSQL. All valid keys see the same models and scheduling policy. Keep key format open. |
| Body `model` | Public group identifier. A group can name concrete models explicitly or select models by capability tags. For example, a configured `vision` group can select any model tagged `vision`. Resolve group membership before considering preferences. |
| `X-SpecificModel` | Prefer this concrete model when eligible and accessible. Allow fallback within the requested group. |
| `X-ExpectedLatency` | Accept exactly five classes in descending urgency: `immediate`, `conversation`, `reactive_job`, `background`, and `batch`. Default to `conversation` when omitted. These classes guide scheduling and do not promise a deadline. |
| `X-Oneshot` | Boolean, default false. When true, skip cache affinity, discard any follow-up routing association, and request no KV retention where the adapter supports it. The model may stay loaded for other requests. |
| Body `prompt_cache_key` | Use the standard OpenAI field for a client-supplied affinity hint. Scope it to the caller and compatible model, and treat a miss as a normal request. `X-Oneshot` takes precedence. Omit `X-CacheId` for this contract. |
| `X-Capabilities` | Comma-separated required tags such as `vision,tool_use`. Trim and deduplicate. A candidate must satisfy **all** tags and the capabilities implied by the supported payload features. |
| `X-SourceSystem` | Record the supplied source ID, falling back to `User-Agent` when absent or blank. Record an unknown source if both are absent. Use it for attribution only. |
| `X-Async`, `X-CallbackUrl` | Default to synchronous execution. With `X-Async: true`, require a valid callback destination and return `201 Created` with `{"submission_id":"…"}` only after the submission and destination commit. Reject invalid combinations before creating work. |

OpenAI defines `prompt_cache_key` as a cache optimization hint. It fits the scheduling use case. An opaque, router-issued handle that restores a particular backend KV slot would be a separate feature with its own lifetime and ownership rules. Each request still carries the context required for a cold run. [OpenAI Chat Completions reference](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create)

Generate a request ID in middleware and return it in `X-Request-Id`, including on errors. Generate a separate router instance ID for each process start. Persist both on each admitted submission, alongside its stable submission ID, mode, originating key identifier, validated routing metadata and the request needed for execution. Keep the accepting instance ID immutable. Record the executing instance on each dispatch attempt.

## Milestones

### 1. Admit requests and recover durable state

Add the first domain migration in `Data.Postgres`. Represent submission execution, dispatch attempts and callback delivery as distinct lifecycles. A completed inference can still have a pending callback. Keep queue membership, outcomes and retry decisions in PostgreSQL. In-memory waiters, node observations and wake-up signals can be rebuilt.

Load node, model and alias defaults from configuration files. Define precedence for mutable settings as file defaults, then runtime configuration, then persisted overrides. Validate an effective configuration before activating it. Read the database connection and bootstrap credential before applying database overrides. Support the initial API key through a Docker environment variable or mounted secret file. Seed its verifier on first initialization, avoid storing or logging the raw key, and ensure subsequent starts cannot silently recreate a revoked key.

**Acceptance.** Against real PostgreSQL, a valid key can submit and an invalid key gets `401` without creating a row. A malformed header or unknown group returns a client error. Repeated startup preserves the bootstrap and configuration state. On startup, before dispatch resumes, mark every outstanding synchronous submission from an earlier instance abandoned. Preserve queued asynchronous work and stored results awaiting delivery.

### 2. Complete one synchronous request on llama.cpp

Define the smallest backend contract needed in `InferenceClient` and implement it in `LlamaCppInference`. Introduce the singleton scheduler with one eligible pair and one available slot. Persist the submission, wake the scheduler after commit, record a dispatch attempt, call the backend, persist its outcome, then signal the HTTP waiter. Keep the HTTP handler cancellation-aware without holding a database transaction or connection while waiting. Register the waiter before work becomes dispatchable, or recheck durable completion after registration.

On client disconnect, release the waiter, cancel queued synchronous work, and propagate cancellation to an active backend call when supported. A disconnect can leave a submission durably queued until PostgreSQL recovers. Before claiming synchronous work, confirm that its waiter is live and coordinate the claim with disconnect handling. A late result must not reopen an abandoned submission. Once an asynchronous submission commits, the accepting HTTP connection has no role in its lifetime.

**Acceptance.** A standard Chat Completions client receives one response through Tokueue from a real llama.cpp server. In CI, a deterministic backend double exercises immediate completion, backend failure and disconnects before and during dispatch. A restart during an active synchronous call leaves no orphaned waiter or runnable submission. Capture queue wait and inference duration on this first path.

### 3. Schedule across machines and manage model residency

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

Milestones 1 and 2 form the first end-to-end checkpoint. Milestone 3 adds the routing behavior that distinguishes Tokueue. Milestone 4 can begin once the durable lifecycle and backend error contract are stable. Apply the repository's TDD and full unit coverage requirements throughout, with PostgreSQL Testcontainers for persistence and restart tests. Keep real-model smoke tests separate from routine PR CI so contributors can run the suite without inference hardware.

Future operational endpoints and a dashboard can expose queue age, node health and residency, dispatch history and callback backlog from the same recorded state. Their API and UI design are deferred.
