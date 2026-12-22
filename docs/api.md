# Calling the API

Use a bearer key for `GET /v1/models` and `POST /v1/chat/completions`. The model list returns configured group aliases even when a backend is offline. For a first request, see the [curl example](../README.md#run-a-local-completion).

## Model limits

Each entry in the authenticated `GET /v1/models` response can include token limits. The dashboard shows the same values under **Live routing → Model limits**.

```json
{
  "id": "qwen3.8-flash-coder",
  "object": "model",
  "created": 0,
  "owned_by": "tokueue",
  "context_length": 262144
}
```

- `context_length` is the shared prompt and completion budget for **one request**. Two parallel slots with 262144 tokens each still give one request 262144 tokens.
- `max_input_tokens` and `max_output_tokens` appear independently when the backend reports those fields. Both must fit within the shared budget. `MaxInputBytes` measures request bytes and cannot supply a token limit.
- Each field is the minimum across eligible models and nodes, including busy and unloaded targets. If any target lacks that limit, the field is omitted and the dashboard shows a dash. An individual request can still fit a larger eligible route.

Tokueue reads per-slot `context_length` from llama.cpp's `/models` inventory without loading the model. Smaller worker slot sizes, discovery profile limits and the operator's `Routing__Models__local__ContextTokens` cap take precedence. Replace `local` with the configured model ID. Only fresh observations contribute. A manual cap remains visible between probes or during an outage. A retained automatic ID loses its reported limits until discovery succeeds again.

Budget for message formatting, tool definitions and output. A requested completion that leaves no room for input or exceeds every eligible output limit returns HTTP 400 with `error.code` set to `context_length_exceeded`. A llama.cpp context overflow uses the same code, including in an error event after streaming starts. Prompt estimates help rank targets. The backend determines actual token counts. Use `usage.prompt_tokens`, `usage.completion_tokens` and `usage.total_tokens` for accounting. With streaming and `include_usage`, read the final usage chunk before `[DONE]`. Missing counters are unknown.

## OpenCode

Tested with OpenCode **1.19.6** and its custom OpenAI-compatible provider. Neither `opencode models tokueue --verbose` nor a chat run fetched `/v1/models`. Without explicit limits the CLI showed zero context and output. Copy the alias and its context into `opencode.json`, then update them when routing changes. Set `TOKUEUE_KEY` in the environment.

```json
{
  "model": "tokueue/qwen3.8-flash-coder",
  "provider": {
    "tokueue": {
      "name": "Tokueue",
      "npm": "@ai-sdk/openai-compatible",
      "options": {
        "baseURL": "http://127.0.0.1:8080/v1",
        "apiKey": "{env:TOKUEUE_KEY}"
      },
      "models": {
        "qwen3.8-flash-coder": {
          "limit": { "context": 262144, "output": 8192 }
        }
      }
    }
  }
}
```

Here 8192 is an example output budget. Choose a value below the context and within any `max_output_tokens`. Add `limit.input` if a separate input ceiling is known. Verify the values with `opencode models tokueue --verbose`. This client requested streaming usage automatically. For agent tools, use a manual group with a tool-capable model tagged `tool_use`, for example `Routing__Models__local__Capabilities=tool_use`. Automatic discovery IDs currently support text chat only.

Check the [OpenCode provider documentation](https://opencode.ai/docs/providers/) for your version. Versions using `providers`, `package` and `settings` have a different configuration schema.

## Chat and streaming

With [discovery enabled](discovery.md), the list also contains revision-specific automatic IDs. Submit the full ID unchanged. A missing group returns `model_not_found` at admission. Queued work whose exact revision disappears returns `model_removed`.

Send `model` and a nonempty `messages` array. The backend supplies the choices, finish reasons and usage. Function tools and inline base64 images need eligible models tagged `tool_use` and `vision` respectively. Remote image URLs, audio and unsupported request options return `unsupported_option`.

Set `"stream": true` for Server-Sent Events. Add `"stream_options": {"include_usage": true}` for usage when available. A successful stream ends with `[DONE]` after the terminal status commits. A failure after the stream opens arrives as a final error event. Disconnecting cancels synchronous inference.

| Optional input | Effect |
| --- | --- |
| `X-ExpectedLatency` | In descending urgency, `immediate`, `conversation` (default), `reactive_job`, `background`, `batch`. Older work gains priority. |
| `X-SpecificModel` | Prefer one eligible model within the requested group. Other models in the group can still serve it. |
| `X-Capabilities` | Require every tag in a comma-separated list. |
| `prompt_cache_key` (JSON field) | Prefer a warm cache for the same caller and model. `X-Oneshot: true` skips this hint and asks llama.cpp to skip cache reuse. |
| `X-SourceSystem` | Label the caller in status views. Short identifiers can appear verbatim to users with access to the key. |

For a failed call, use the response's `X-Request-Id` to find its admission and dispatch logs.

## Async callbacks

First configure a trusted receiver on the router. Both the exact URL and its allowed destination addresses are required. The default allowlist is empty. For a receiver at `192.168.10.20`, pass these settings when starting the container.

```sh
-e Callbacks__Destinations__worker__Url=https://worker.lan/results \
-e Callbacks__Destinations__worker__Addresses=192.168.10.20/32
```

Add these headers to a non-streaming Chat Completions request.

```http
X-Async: true
X-CallbackUrl: https://worker.lan/results
```

A `201 Created` with `{"submission_id":"…"}` means PostgreSQL accepted the job. The client can disconnect. Tokueue POSTs the stored completion or OpenAI-shaped error to the receiver, with `X-Tokueue-Submission-Id` and `X-Tokueue-Delivery-Id`.

Record the result durably and return `2xx`. Deduplicate by delivery ID because a lost acknowledgment can repeat a POST. Timeouts, connection failures, `408`, `429` and `5xx` retry with backoff, up to eight total attempts by default. Redirects are never followed. Delivery retries reuse the stored result.

## Per-key validators

A global admin can edit a key under **Keys and accounts** with OIDC or **API keys** in shared mode. See [dashboard access](zitadel.md) before enabling validators. Leave either URL empty to disable that check. Each configured endpoint receives an HTTP POST with the complete chat request JSON before inference or the complete outgoing response before delivery. Only use trusted endpoints. These URLs are controlled by global admins and are independent of the client callback allowlist. Restrict outbound access accordingly. Prefer HTTPS. A validator receives private prompts or completions without the caller's bearer credential.

| Header | Value |
| --- | --- |
| `X-Tokueue-Key-Id` | API key UUID |
| `X-Tokueue-Model` | Resolved backend model, even when the request body specifies a group |
| `X-Tokueue-Endpoint` | `/v1/chat/completions` |
| `X-Tokueue-Request-Id` | Same UUID on both checks and in the caller's `X-Request-Id` |

| Validator result | Default behavior | Allow without verification |
| --- | --- | --- |
| 2xx or 3xx | Accept, without following redirects | Accept |
| 4xx except 404 | Return the validator status, content type and body bytes | Same |
| 404 | Return the validator rejection | Accept |
| 5xx except 504 | Return 502 with `model call error - validator error` | Same |
| 504, no response, connection failure or timeout | Return the same generic 502 | Accept |

Validator calls run without reserving backend slots. After a successful request check, the scheduler rechecks capacity and the selected model. A different model, revision or request validation policy requires a new check. Request rejection skips inference and produces no execution sample. Response rejection suppresses the model output while preserving backend timing and token counts. Validator latency contributes to end-to-end time. Backend timing and time to first token measure inference alone.

An unreadable or oversized rejection body fails closed. The rejection body limit is 32 MiB. With response validation enabled, streaming waits for the full SSE body, including the terminal event, before releasing any bytes. If the backend fails while the stream is buffered, the client receives an HTTP error with a JSON body unless the validator replaces it. Without a response check, streaming stays incremental. The model catalog makes no model call and skips both checks.

Async admission still returns 201 before model selection. Validation runs at dispatch. A rejected job delivers the rejection to the configured callback instead of a completion. For a validator 4xx the callback POST carries its exact body and media type with `X-Tokueue-Validator-Status` set to the rejection code. The receiver acknowledges delivery as usual. Delivery retries do not rerun inference or validation.
