# Runtime discovery for llama.cpp routers

**Discovery is off by default.** Fixed servers and ordinary static routes need no changes. On a discovery node, FleetObserver reads the existing `/props` and `/models` responses. It never searches a filesystem, asks the router to reload, or loads a model to identify it. An unloaded eligible model appears in authenticated `GET /v1/models` after a successful scan. Send the exact returned ID as `model` to `POST /v1/chat/completions`. The existing scheduler handles preparation, streaming, validation and async work.

**Check the backend contract below before enabling this.** An ordinary list of GGUF names, presets and file sizes is insufficient. A router or trusted local proxy must supply the inventory evidence, memory sample and revision enforcement described here. Tokueue does not install or modify that component. A new GGUF needs no Tokueue edit once the producer provides this evidence automatically for new entries.

## Configure one node

The following example overlays the shipped configuration. Use your actual private URL, capacity limits and validated model estimates. Here the two public aliases share one manually configured backend. The budget of 96,256 MiB is 94 GiB after reserves.

```json
{
  "Routing": {
    "Nodes": {
      "local": {
        "BaseUrl": "https://router.example/inference",
        "MaxSlots": 2,
        "MemoryBudgetMiB": 96256,
        "DiscoverModels": true
      }
    },
    "Models": {
      "local": {
        "BackendModel": "coder",
        "Nodes": "local",
        "EstimatedMemoryMiB": 77824,
        "ContextTokens": 262144
      }
    },
    "Groups": {
      "default": { "Models": "local" },
      "qwen3.8-flash-coder": { "Models": "local" }
    },
    "Observation": {
      "PollIntervalMs": 2000,
      "ProbeTimeoutMs": 1500,
      "MaxConcurrentProbes": 4,
      "DiscoveryMaxAgeMs": 60000,
      "MemoryMaxAgeMs": 5000
    },
    "Downloads": { "Enabled": false }
  }
}
```

For another independent node, add settings such as the following in the host environment.

```sh
Routing__Nodes__west__BaseUrl=https://west.example/inference
Routing__Nodes__west__DiscoverModels=true
Routing__Nodes__west__MaxSlots=2
Routing__Nodes__west__MemoryBudgetMiB=49152
```

If the backend requires bearer authentication, set `BackendAuth__west__BaseUrl=https://west.example/inference` and inject `BackendAuth__west__Token` from the host's secret store. Use a separate entry for each protected base URL, including `local` when needed. Use TLS. Never put tokens in URLs, routing overrides, examples or model names. Credentials are bound to an exact scheme, host, port and path prefix independently of database routing overrides. Only the six machine and chat paths receive them. Redirects are disabled. Client API keys, validator credentials and dashboard access are independent.

Each routing setting above accepts a PostgreSQL override with colon separators such as `Routing:Nodes:west:DiscoverModels`. Settings apply at startup. Set a positive memory budget and the same opt-in for every alias of a physical endpoint. The strictest budget and slot limits apply. Keep downloads off globally when any node opts in. Keep fixed servers on static routing.

## Backend contract

Give Tokueue exclusive control over inference, loads and evictions. Keep workers offline, autoload disabled, slots visible and automatic memory eviction disabled. The observer uses the existing child slot and property calls only for running or sleeping workers with `autoload=0`. Chat also uses `autoload=0`. Keep the current explicit load and unload routes. No additional inbound route, polling process or per-admission backend read is needed.

1. `GET /props` must identify a router with `role: "router"`, `models_autoload: false` and a nonnegative integer `max_instances`. Zero means no instance-count ceiling. The memory ceiling still applies.
2. Enrich `GET /models` inline. Preserve standard status, effective preset and args, including offline evidence, for unloaded and loaded entries. Never place secrets in this information. The JSON below is a **synthetic test fixture**. Generate the current sample time, revision and capacity values for each real installation.
3. Enforce `X-Tokueue-Revision` on model load, unload and both chat modes when supplied. Compare the expected lowercase digest to the selected artifact atomically with the operation. Reject a mismatch before acting with HTTP 412 and a generic OpenAI error for chat. Keep an already running request bound to its original worker until it finishes. Permit only idle, unpinned unloads and enforce capacity at the backend if other processes can consume memory after sampling. Only advertise `revision_guard` when these checks work.

```json
{
  "tokueue": {
    "complete": true,
    "count": 1,
    "revision_guard": true,
    "sampled_at": "2026-12-21T00:00:00Z",
    "available_mib": 18432
  },
  "data": [
    {
      "id": "gpt-oss-20b-mxfp4",
      "aliases": [],
      "status": {
        "value": "unloaded",
        "args": ["llama-server", "--offline"],
        "preset": "[gpt-oss-20b-mxfp4]\noffline = 1\n"
      },
      "tokueue": {
        "kind": "chat",
        "local": true,
        "complete": true,
        "revision": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        "quantization": "mxfp4",
        "context": 16384,
        "estimated_mib": 17408,
        "pinned": false
      }
    }
  ]
}
```

| Evidence | Meaning |
| --- | --- |
| Top-level `complete`, `count` | One coherent, exhaustive inventory including all workers and unloaded registrations. Count must match the array length, including exclusions. Mark partial scans incomplete. Use at most 1,024 entries and 32 aliases per entry. Names and aliases must be unique ignoring case. |
| `kind`, `local`, `complete` per entry | Positively verified local, complete, ordinary offline chat worker. Verify every shard, worker type and actual options. Never attest a remote resolver, embedding worker, projector, speculative worker, draft or download as chat. Do not copy these assertions from an unverified preset. |
| `revision` | 64 hexadecimal digits identifying immutable content and effective worker settings. Change it on replacement, including a change to the runnable configuration. Keep it stable across unloads, scans and restarts. |
| `context`, `quantization` | Positive context tokens per slot and a short supported technical quantization such as `iq1_m`, `q8_0` or `mxfp4`. Lower observed context limits and configured restrictions win. |
| `estimated_mib`, optional `measured_mib` | Positive integer peak allocation estimate and current attributable resident allocation when available. Omit unknown measurements. Never derive device usage from file size. |
| Optional `pinned` | Boolean. True prevents eviction. Sleeping workers are excluded on discovery nodes because waking can allocate memory outside an explicit load. |
| `sampled_at`, `available_mib` | Current UTC timestamp and nonnegative integer headroom safe for **additional** peak allocations after all other commitments. Synchronize clocks. Missing, stale or future samples block cold starts. Refresh the sample after every load and unload. |

The producer must establish facts Tokueue cannot infer remotely. Treat model metadata as untrusted even behind authentication. The adapter checks typed values and offline evidence, rejects conflicting worker options and never exports preset text, arguments or paths as discovery diagnostics.

## Memory and concurrency

Use MiB consistently. The node budget limits the sum of peak model charges. Deduct OS, service, driver, runtime and safety reserves when setting it. Each estimate must cover peak weight allocations, KV/cache at configured context and parallelism, buffers, scratch space, staging and model-specific runtime overhead. An explicit `EstimatedMemoryMiB` is a trusted floor. The higher of the configured estimate, discovered estimate and observed allocation is charged. A lower measurement cannot release the configured safety margin. An unknown occupied footprint blocks cold loading.

- On unified memory, count shared pages once, including CPU-mapped working sets. Report headroom after other applications, the OS reserve and unconsumed portions of peak commitments.
- With separate host and accelerator pools, use a conservative common bound. Charge combined peak host and device requirements and report at most the smallest safe remaining headroom across constrained pools. Include host allocation for CPU-only and partially offloaded models. This can defer an otherwise feasible placement. Do not opt in if the producer cannot establish a safe bound.
- The scheduler reserves pending models once per physical endpoint and canonical ID. It considers idle reclamation only for known workers, credits only measured memory toward new device headroom, and verifies the result before loading. Management serializes controls per physical endpoint. A new load waits for prior loads to settle and a fresh sample. Busy, pinned, reserved or unverified residents cannot be evicted.

For the example above, a 76 GiB coder and a 17 GiB GPT-OSS worker fit the estimated 94 GiB budget and two-instance cap if live headroom permits. A 75 GiB third worker must wait or displace an idle worker. These numbers illustrate scheduling, not measured hardware performance.

## Verify auto-discovery

After enabling a node, wait for a complete scan in **Live routing → Model inventory**. Compare its eligible, unmapped entries with the model list. Listing models does not load them.

```sh
curl --fail-with-body http://127.0.0.1:8080/v1/models \
  -H "Authorization: Bearer $Bootstrap__ApiKey"
```

Copy one full `auto-` ID into the [completion example](../README.md#run-a-local-completion) in place of `default`. Sending the request can load a worker or reclaim an idle one. Check the selected model and queue reason in the dashboard. If only manual names appear, check the last complete scan, exclusions and manual mappings before changing memory limits. If the producer replaces a revision, list models again and use the new ID for new requests.

## Identity, reconciliation and operations

Use a lowercase technical backend ID such as `qwen4-35b-a3b-q8-0`, including family, size when applicable, variant and quantization. Use letters and digits with single dot, underscore or hyphen separators, at least one hyphen and one digit, and at most 48 characters. Begin with a letter. Keep each component within 16 characters. Generic, reserved, credential-like and path-like names are excluded. Backend aliases never become new public groups.

Automatic IDs have the form `auto-<technical-name>-<20 hex digits>`. The name includes quantization. The suffix binds the lexically first node alias, exact backend ID, revision and quantization. This distinguishes identical names on different nodes and prevents a replacement from inheriting queued work. Keep node names stable. Startup rejects explicitly configured groups matching the revision-qualified automatic namespace, even with discovery disabled. Generated IDs over 80 characters or conflicting with explicitly configured names are excluded. A manual backend match, including by alias, suppresses automatic publication for that physical model. Automatic models are plain text chat only. Manual capability tags, context limits, byte limits and group memberships remain in effect.

The in-memory catalog version changes when routes change. A successful complete scan confirms removals. A failed or partial scan blocks dispatch while retaining the last good routes until the configured age limit, checked on observation. If a complete inventory contains one previously valid row with incomplete metadata, only that route is held until its own deadline. Dispatch freshness also expires independently. After restart the observer rebuilds the catalog. Failed or partial scans leave a node in `starting` until its first complete inventory, even beyond the freshness window. Queued automatic jobs with no known route wait for initial discovery. A missing exact revision yields `model_removed` in the synchronous error or async callback. Refresh the list and explicitly choose a model before resubmitting. Already dispatched work keeps its lease.

Global administrators can inspect **Live routing → Model inventory**. All aliases for a physical endpoint select the same inventory, displayed under its first alias. Check the last success time before relying on retained rows. `incomplete_inventory` covers missing completeness or revision guarantees, ambiguous aliases and unsupported router settings. `missing_metadata`, `invalid_memory`, `unsupported_worker`, `unsafe_id` and `over_budget` indicate producer or policy problems. `missing_memory` or `capacity_pending` means preparation is waiting for telemetry or load completion. Use the producer's local diagnostics for unsafe names.

### Migration and rollback

1. Save current routing overrides and the pinned image reference. Verify the contract with an isolated router, including a stale revision rejection and a cold inventory. Keep all existing aliases needed by clients.
2. Opt in once and restart using the [single-instance upgrade procedure](running.md#storage-and-upgrades). Check the admin inventory and authenticated model list. Make a small chat request and check actual residency. New eligible registrations then appear without a Tokueue restart.
3. To retire a static route, drain its work and remove its group references and manual model mapping together. A disabled group alone leaves the physical model manually managed. Keep `default` and any stable named aliases explicitly mapped to the intended backend. Never move a queued automatic ID to a different manual target.
4. To roll back, stop new automatic submissions, drain queued and active work, set `DiscoverModels` false for all aliases, restore static mappings and restart. Remove discovery-specific settings and database override keys before downgrading to a version that rejects them. No schema change or queue rewrite is needed. Undrained automatic jobs cannot resolve on a static-only instance.
