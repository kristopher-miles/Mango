# Generic provider integration for Mango

A hosting program can serve as a Mango provider by exposing its installed models, loaded instances, and lifecycle operations over HTTP. Use LM Studio's native REST v1 routes for management and the inference route that matches each model. The smallest useful host supports two chat models and one resident model at a time. [LM Studio list models](https://lmstudio.ai/docs/developer/rest/list), [load](https://lmstudio.ai/docs/developer/rest/load), [unload](https://lmstudio.ai/docs/developer/rest/unload)

## Connect the host

Each Generic model may report `serving_available` (boolean) and
`serving_unavailable_reason` (text) in `/api/v1/models`. Report false when its
assigned worker or GPU lane cannot accept inference or a load, including a lane
suspended for external work. Mango excludes that model from placement and peer
capacity even when it is unloaded and the host activity cutoff has not been met.
Omission preserves existing provider behavior. Loaded-instance `busy` describes
occupancy; it does not describe readiness of an unloaded model. Providers sharing
multiple GPU lanes must report each model's actual eligible lane readiness, keep
independent lanes available during Mango inference, and refresh inventory when
readiness changes. The provider must still reject an admission race before
inference with the existing admission rejection contract.

Run the provider independently on the Windows machine that owns the models. Bind it to a loopback origin such as `http://127.0.0.1:12345` and serve the routes below at the origin root. Mango accepts loopback HTTP or HTTPS and requires HTTPS for a non-loopback origin. When the provider requires authentication, accept the same `Authorization: Bearer <token>` header on inventory, lifecycle, and inference requests. Mango stores the token on the owning node. Use an HTTP server that accepts chunked request bodies as well as bodies with `Content-Length`. Mango can send HTTP/1.1 requests using `Transfer-Encoding: chunked`.

In Mango, open **Providers and models**, choose **Generic endpoint**, enter the origin and any bearer token, then choose **Managed** and save. **Attached** permits inventory and inference on loaded models. The hosting program owns its process and exposes model load and unload over HTTP.

Under the [serving boundary](requirements/09-recorded-decisions.md#serving-boundary--november-21-2026) pending rollout, the provider owns capacity for lone-model startup and valid inference. Enable **Contributor** on the owning node. Use **Fallback served context** to request a native context at load when needed. Report the actual effective context for routing. Keep local workers attributable to the provider when possible so Mango can distinguish inference and benchmarks from the user's other activity.

Before inference, Mango revalidates the selected Generic instance against current inventory. If it has retired or changed, Mango releases the old reservation and keeps the admitted request resident while refreshing and scheduling again within its original admission deadline. Requests already submitted to inference are never replayed through this recovery path.

## List installed models

The contract is shared by Windows, Linux and macOS contributors. On macOS, run the adapter under Mango's owner account and keep provider engine subprocesses (for example Splash) descended from the HTTP listener so host activity can attribute their work. No additional inventory fields are required for macOS contribution. See [macOS contribution](macos-install.md#serve-local-models) for telemetry limitations and local approval.

`GET /api/v1/models` returns the complete inventory as JSON, including installed models whose `loaded_instances` array is empty. Use a stable, case-sensitive `key` for each model or independently loadable variant. Give each new loaded instance its own opaque, case-sensitive `id` and keep it stable for that load. Use the same instance ID in load responses, inventory, unload requests, and inference. A new load needs a fresh ID, including after server restart, so a stale request cannot target its replacement.

```json
{
  "version": "example-host-1",
  "max_loaded_models": 1,
  "models": [
    {
      "key": "sample-a",
      "type": "llm",
      "display_name": "Sample A",
      "max_context_length": 8192,
      "loaded_instances": [
        {
          "id": "sample-a-1",
          "busy": false,
          "config": { "context_length": 4096, "parallel": 1 }
        }
      ]
    },
    {
      "key": "sample-b",
      "type": "llm",
      "loaded_instances": []
    }
  ]
}
```

| Field | Contract |
| --- | --- |
| `models` | Required array with up to 256 installed models. Use an empty array for a healthy host with zero installed models. |
| `key`, `type`, `loaded_instances` | Required on each model. Keys must be unique and nonempty. Instance IDs must be nonempty and unique across the endpoint. |
| `max_loaded_models` | Optional Mango extension. Set it to the maximum number of distinct model keys that may be resident at once, from 1 to 256. Set it to `1` on a single-model host so Mango can schedule an unload before a cold load. |
| `loads_settled` | Optional boolean. Return `true` only when the same synchronized inventory snapshot confirms that no load is executing, queued, or still running in a detached worker. Omit it or return `false` if any load state is unknown. Mango needs affirmative evidence to clear an interrupted load when the target has no instances. |
| `config.context_length` | Report the effective context in tokens for each loaded instance. Mango can use the owner's configured fallback when the field is absent. `max_context_length` is the model's theoretical maximum. |
| `config.parallel` | Optional integer from 1 to 128 giving the number of concurrent inference requests per loaded instance. Mango defaults to one slot. This is independent of the number of GPU lanes or resident models. |
| `busy` | Optional Mango extension. Report `true` while the instance has any active work and `false` once it is idle. Mango can use an explicit idle observation after a cancelled request. With the field omitted, Mango may need to observe an unload before clearing uncertain work. |
| `active_requests` | Optional Mango extension next to `busy`. For multi-slot instances, report the current number of admitted inference requests (including streams) in the same snapshot. For example, publish `"busy":true,"active_requests":3,"config":{"parallel":8}` while three streams are active. Mango can admit work into the five remaining slots. A busy instance with no count or a zero count is treated as unavailable. Set the count to zero and report `busy:false` when the instance is genuinely idle. |
| `version`, `selected_variant`, `quantization.name`, `format`, `size_bytes` | Optional runtime and artifact metadata. Update the relevant metadata when weights, runtime, or configuration change so Mango can identify the changed deployment. |

Serve a complete, current snapshot on every successful inventory request. Keep resident instances visible while they are busy. If inventory is temporarily unknown, return `503` until it can report authoritative state. Mango treats a successful empty instance list as evidence that the model is unloaded. Inventory has a ten-second timeout and an 8 MiB response limit.

## Load, unload, and swap

| Request | Behavior | Example success response |
| --- | --- | --- |
| `POST /api/v1/models/load` with `{"model":"sample-a","context_length":4096,"echo_load_config":true}` | Load the installed model by key. Use the server default when `context_length` is omitted. Accept `echo_load_config` and report the effective settings in inventory, including `config.parallel`. Publish the new instance once it can accept inference. | `{"type":"llm","status":"loaded","instance_id":"sample-a-1","load_config":{"context_length":4096,"parallel":8}}` |
| `POST /api/v1/models/unload` with `{"instance_id":"sample-a-1"}` | Unload that exact instance. Remove it from inventory once it has stopped and released model memory. Keep the installed model in the list. | `{"instance_id":"sample-a-1"}` |

Serialize changes to resident state with inference admission. Reject a load when capacity is full or an unload when the instance is active with `409`. Use `404` for unknown keys or instance IDs, `400` or `422` for invalid settings, and `507` if the engine cannot allocate model memory. Repeated requests must be safe. In particular, never unload a replacement using a retired instance ID, and never silently evict a model to honor a new load. If a control request disconnects, cancel the transition or finish it and keep inventory authoritative about the resulting state.

After a live load interruption, Mango waits for the load call to end before checking inventory. If the target is absent or has no instances, Mango requires two fresh snapshots with `loads_settled: true` at least two seconds apart. This allows time for a late load to appear. A failed inspection, inconclusive proof or a resident instance resets the empty checks. A resident target can settle when every instance explicitly reports `busy: false` in the same snapshot. A waiting model switch prompts checks on the provider whose work blocks it.

Mango allows up to five minutes for each lifecycle response, then polls inventory for up to 40 seconds to confirm the result. A full single-slot provider can make work reroute or wait. The [YOLO residency policy](yolo.md) governs request-driven unloads. An explicit swap can use **Unload model** followed by **Load model**. Use **Refresh catalog** after direct provider changes.

## Serve inference by instance ID

Mango accepts the provider model identifier or a user-set alias from the client and sends the loaded instance's `id` as the request's `model`. Resolve that exact instance. If a provider echoes a UUID for a loaded instance in the response model field, Mango returns the requested alias or native model name to the client. Admit each request atomically against the instance's capacity. Return HTTP `409` before accepting inference if the instance is gone or cannot accept another request. Include `Mango-Inference-Admission: rejected` only when no inference was accepted. This typed response permits Mango to refresh inventory and retry within the original request deadline, preferring another eligible host. Never attach this header after accepting inference. A plain 409 does not authorize same-node admission recovery. Return another appropriate HTTP error for incompatible inputs. Keep just-in-time loading and automatic eviction disabled on these routes, and stop active inference promptly when its HTTP connection is cancelled. Keep provider-executed tools, web access, and MCP execution disabled for these requests.

| Inventory `type` | Inference contract |
| --- | --- |
| `llm` | `POST /v1/chat/completions`. Support normal JSON completions and streamed chunks with `Content-Type: text/event-stream` ending in `data: [DONE]`. Use `max_tokens` for the output limit. Return an error when a request cannot fit. |
| `embedding` | `POST /v1/embeddings`. Return one indexed float vector per input, all the same length within a batch. `embedding_dimensions` is optional metadata. Mango forwards a client's `dimensions` parameter to the provider. |
| `decision` | `POST /v1/systemone`. Accept System One `state` and named `questions`, and return the corresponding `answers`. |
| `image` | `POST /v1/images/generations`. Accept a text `prompt` and `response_format: "b64_json"`. Mango forwards options such as `size` and `steps` using those field names. Return synchronous image bytes encoded in `data[].b64_json`. |
| `transcription` | `POST /v1/audio/transcriptions`. Accept a multipart `file` and `model` instance ID, plus supported language, response format, and timestamp options. Return the requested text or structured transcription. |
| `speech` | `POST /v1/audio/speech`. Accept text `input`, a supported `voice`, and the requested `response_format`. Return the audio bytes with the matching content type. |

A typed decision model uses `type: "decision"` and needs no chat, tool, or structured-output capability flag. This example advertises a text-only model with a 4096-token context.

```json
{"key":"sample-decision","type":"decision","input_modalities":["text"],"max_context_length":4096,"loaded_instances":[{"id":"sample-decision-load-1","busy":false,"config":{"context_length":4096,"parallel":1}}]}
```

Keep the installed row with `loaded_instances: []` while unloaded. Forward `state` and named `questions` to the native System One operation and preserve its typed `answers`. Enforce the model's state, question, option, and score limits at the provider. Generic inventory omits these operation-specific limits. Mango estimates prompt size from UTF-8 bytes. A request remains routable when that estimate exceeds the reported token context. The provider determines actual input capacity and returns an appropriate error without truncating the request or claiming a larger context.

The three media types use the same inventory and lifecycle operations. Leave **Fallback served context** blank for them. The provider enforces its image and audio capacity. Give each independently loadable operation its own model key, even when two operations share weights.

Chat models can report supported reasoning settings in `capabilities.reasoning.allowed_options` or `reasoning_efforts`. Mango exposes their common values in the corresponding public model row.

Only advertise features that work on the corresponding inference route. Set `capabilities.vision` or `has_vision_adapter` for inline image input, `capabilities.trained_for_tool_use` for client-executed function calls, and `capabilities.structured_output` for structured chat output. For chat benchmarks, include usage with `prompt_tokens` and `completion_tokens` when requested with `stream_options.include_usage`. [Chat completions](https://lmstudio.ai/docs/developer/openai-compat/chat-completions), [embeddings](https://lmstudio.ai/docs/developer/openai-compat/embeddings), [System One](https://lmstudio.ai/docs/developer/jev-compat/systemone)

## Run the reference endpoint

From the repository root, run the [loopback fixture](../tests/Mango.Tests/GenericProviderChecks.cs) with the SDK in `global.json`. It serves two fake chat models with one shared slot and prints its origin. Register it as a **Generic endpoint** using the sample bearer token `mango-fixture-token`.

```powershell
dotnet run --project tests/Mango.Tests -c Release -- --generic-provider-fixture
```

To exercise a scheduled swap on the single-slot fixture, configure the two sample models with a 4096-token native served context. Load `sample-a`, then send a request for `sample-b` to Mango's `/v1/chat/completions`. With no eligible alternate, the request waits for active work on `sample-a` to finish, confirms its unload, and loads only `sample-b`. Use a scoped key or the authorized local session.

To exercise the HTTP contract directly, substitute the printed origin for `<origin>` and run this against a fresh fixture.

```powershell
$origin = '<origin>'
$headers = @{ Authorization = 'Bearer mango-fixture-token' }
function Invoke-Lifecycle($action, $body) {
    Invoke-RestMethod "$origin/api/v1/models/$action" -Method Post -Headers $headers `
        -ContentType application/json -Body ($body | ConvertTo-Json)
}

Invoke-RestMethod "$origin/api/v1/models" -Headers $headers
$first = Invoke-Lifecycle load @{ model = 'sample-a'; context_length = 4096; echo_load_config = $true }
Invoke-Lifecycle unload @{ instance_id = $first.instance_id }
$second = Invoke-Lifecycle load @{ model = 'sample-b'; context_length = 4096; echo_load_config = $true }
Invoke-RestMethod "$origin/v1/chat/completions" -Method Post -Headers $headers `
    -ContentType application/json -Body (@{
        model = $second.instance_id
        messages = @(@{ role = 'user'; content = 'Say hello.' })
        max_tokens = 32
    } | ConvertTo-Json -Depth 5)
Invoke-Lifecycle unload @{ instance_id = $second.instance_id }
```

Run `dotnet run --project tests/Mango.Tests -c Release` to check discovery, load context, a scheduled single-slot swap, streaming, restart, and attached mode against the same fixture.


### Optional memory evidence for co-residency

A model inventory row can report `load_peak_bytes` for its actual local load configuration. For example, `{"ram":1073741824,"devices":{"GPU-ID":536870912},"context_length":8192}` describes an additional 1 GiB of host RAM and 512 MiB on the identified discrete GPU at the configured context. Omit `context_length` for provider defaults. Supply device IDs from Mango's local resource observation. Report zero for a known unused discrete device and omit unknown values. Include shared or integrated GPU memory in the RAM peak. An owner override takes precedence for its supplied pool. This evidence applies when an additional non-YOLO model would share the host.

### Independent residency lanes

An optional model row `residency_lane` declares an independent provider-managed residency lane. Use a stable, case-sensitive nonempty string (up to 512 characters, no control characters), for example `"primary"` or `"secondary"`. Omit the field for ordinary residency checks. Each lane holds one model key; the provider owns memory fit and admission within its endpoint and must reject loads that conflict with active work or exceed its declared `max_loaded_models`.

For a managed Generic endpoint with explicit `max_loaded_models`, when the target and every local resident are annotated on that same endpoint and use the same resource mode, Mango releases only residents in the target lane. Residents in different lanes survive cold loads even without comparable memory measurements. Additional-load resource reservations use the same scope and defer memory admission to the provider. Warm requests retain their residents, and same-lane active or settling work must finish before replacement. Endpoint capacity refusal never licenses eviction of a different lane. Mixed endpoints, missing annotations, attached or exclusive providers, and resource mode switches retain ordinary checks.
