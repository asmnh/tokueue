# Calling the API

Use a bearer key for `GET /v1/models` and `POST /v1/chat/completions`. The model list returns configured group aliases even when a backend is offline. For a first request, see the [curl example](../README.md#run-a-local-completion).

## Chat and streaming

Send `model` and a nonempty `messages` array. The backend supplies the choices, finish reasons and usage. Function tools and inline base64 images need eligible models tagged `tool_use` and `vision` respectively. Remote image URLs, audio and unsupported request options return `unsupported_option`.

Set `"stream": true` for Server-Sent Events. Add `"stream_options": {"include_usage": true}` for usage when available. A successful stream ends with `[DONE]` after the terminal status commits. A failure after the stream opens arrives as a final error event. Disconnecting cancels synchronous inference.

| Optional input | Effect |
| --- | --- |
| `X-ExpectedLatency` | In descending urgency, `immediate`, `conversation` (default), `reactive_job`, `background`, `batch`. Older work gains priority. |
| `X-SpecificModel` | Prefer one eligible model within the requested group. Other models in the group can still serve it. |
| `X-Capabilities` | Require every tag in a comma-separated list. |
| `prompt_cache_key` (JSON field) | Prefer a warm cache for the same caller and model. `X-Oneshot: true` skips this hint and asks llama.cpp to skip cache reuse. |
| `X-SourceSystem` | Label the caller in status views. Short identifiers can appear verbatim on the anonymous dashboard. |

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
