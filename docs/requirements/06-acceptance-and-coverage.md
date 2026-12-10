# Mango acceptance and specification coverage

These are acceptance scenarios. Qualification requires recorded results on the relevant providers and hardware. The serving-boundary scenarios track the November 21, 2026 decision.

## Acceptance scenarios

| ID | Setup and observable result | Requirements and status |
| --- | --- | --- |
| AC-01 | Create a one-node network, export its recovery record, then restart. The node reconnects without requiring the master password for ordinary inference. | AUTH-01–03, NET-01; C/I |
| AC-02 | A new machine on a different physical network discovers and joins through Tailscale after Mango authentication. A tailnet device without enrollment cannot use peer authority. | NET-01–07, SCOPE-03; C/I; discovery details Q02/Q05 |
| AC-03 | Two networks share a display name. First enrollment identifies the intended fingerprint rather than selecting the fastest responder. | NET-04–05; I/P Q05 |
| AC-04 | Concurrently edit configuration and reenroll stale peers without a majority. Master-authorized newest changes converge, ties resolve deterministically, and stable node identity/join ordering is retained. | NET-05, SYNC-03–05; C/I Q05 |
| AC-05 | Advance simulated timers through 15 idle minutes with 20 peers and unchanged models. Count control traffic and periodic work and verify there are no recurrent full catalog scans. Report dependency footprint separately. | NFR-01–03, SYNC-01/06; C/P Q01/Q22 |
| AC-06 | Change availability, lose a pushed delta, then reconnect or perform daily/manual reconciliation. Peers converge without resurrecting removed models or fetching every full catalog for every event. | SYNC-01–07; C/I/P Q05/Q22 |
| AC-07 | Remove the first node. Reachable nodes still route inference, and the next eligible lowest-join-ID peer can collect logs. | SCOPE-02, LOG-10–12; C/I/P Q05/Q25 |
| AC-08 | Create a key on one node and immediately use it on a peer that missed the push. A sequential, bounded lookup recovers a verifiable record. A known wrong secret does not trigger lookup. | KEY-01/05–07; C/I/P Q07/Q08 |
| AC-09 | Flood an internet ingress with random key IDs, repeated IDs, varied source addresses, and oversized bodies. Peer queries, memory, and CPU stay bounded; ordinary known-key requests retain service within stated capacity. | KEY-06–08, NFR-05; I/P Q08 |
| AC-10 | A low-priority text key tries high priority, image generation, and administration. Every route, including forwarding through another peer, preserves its scope and fixed priority. | KEY-01–03, AUTH-07; C/I/P Q04/Q08 |
| AC-11 | Revoke a key, disconnect a peer, and rejoin it. It reconciles before service if another peer is reachable. If isolated, its local key record can serve, including the accepted stale-key case; known revocations never resurrect. | KEY-09–11; C/I Q07 |
| AC-12 | Perform full reset. Keys and private logs are cleared; model aliases, capabilities, inventory, and matching benchmarks survive. Reenrollment uses new authority; old snapshots cannot restore old access or logs. | AUTH-05–06; C/I Q06 |
| AC-13 | Enable public ingress. Valid HTTPS inference works from outside Tailscale; enrollment, GUI, log download, and provider management are unreachable through that public surface. | PUBLIC-01–04; C/I/P Q03 |
| AC-14 | Qualify each supported provider/version/profile. Inventory, inference, streaming, cancellation, limits, and declared management operations agree with observations; unsupported operations are explicit. | PROVIDER-01–07, API-01–04; C/I/P Q09/Q10 |
| AC-15 | Send a provider-side code execution request through a localhost-backed ingress. It does not gain host execution under an inference-only key. Client-executed tool-call output still works where supported. | API-05; P Q11 |
| AC-16 | Alias GGUF and MLX variants together. Matching modalities are accepted despite different quality; conflicting modalities are rejected. A feature unsupported by one deployment is routed only to an eligible one. | MODEL-01–05; C/I/P Q12 |
| AC-17 | A shared embedding alias has incompatible dimensions or different vector spaces. Apply the approved output-contract/pinning policy and show the limitation without pretending to assess intelligence. | MODEL-06; P Q12 |
| AC-18 | The model's theoretical context exceeds its served context. Requests just within the served total budget succeed; those above it are rejected or use a different eligible deployment. Include template, tools, output reserve, and multimodal overhead. | CONTEXT-01–04; C/I/P Q13 |
| AC-19 | A running or settling benchmark can occupy its slot. When convenient waits five locally idle minutes and yields to client work. An idle host with missing, incomplete, or failed profiles still forwards valid requests. A chat provider without a tokenizer can qualify its served context using provider-reported counts. After a full-context input refusal, allow one smaller sample and reuse its actual size. If a chat model advertises image input and rejects a text-only benchmark, measure a representative image request. If a speech model rejects the long sample, measure a shorter sample and record its actual size. | BENCH-01–06; Q13 as amended |
| AC-20 | Try an additional non-YOLO load whose simultaneous RAM or per-device VRAM requirement exceeds the available pool. Verify reroute, or wait for conflicting work and release the required residents before loading. Exercise matching measurements, explicit overrides, unknown evidence, unified memory, separate GPUs, and racing loads. | MEMORY-01–06, MOVE-01; Q14 as amended |
| AC-21 | Mango inference, benchmarks, and memory pressure alone leave contribution active. Sustained attributable user activity suspends local serving including YOLO, attempts authorized release, and keeps ingress routing. The UI and peers show the pause and reason with the owner's role. Activity renews the quiet interval. With an unload that leaves a YOLO model resident, verify the failed release is reported and eligible inference resumes after quiet. | RESOURCE-01–07; Q15 as amended |
| AC-21a | Send requests through Mango to managed Basalt and Strata in both directions. Verify only the selected engine stays resident. During an owned stream, trigger activity release and verify the job exits without waiting for generation. Include a large inline image in a Basalt chat and verify the original media reaches the model. | Managed Basalt, December 9 |
| AC-22 | Restart a contributor with a legacy saved release fault or cooldown and verify that fresh inventory can serve a loaded model. Confirm that newly observed native work still fences conflicting operations. Manual leech survives restart and an expired automatic cooldown. Peer edits cannot change the owner's external activity settings, YOLO, or checked co-residency settings. | RESOURCE-05, UI-02 |
| AC-23 | With comparable idle workers serving one alias, prefer the highest benchmarked chat generation rate. Hold it busy and verify an independent request starts on another eligible worker, including when that worker lacks benchmark data. If both nodes are active, verify work can start on an independent provider slot. Retry only after safe ownership settlement. | QUEUE-01–03, ROUTE-01 |
| AC-23a | Report native busy on the faster pooled deployment while Mango has no active work there. Verify a fresh busy report routes elsewhere, then end native work without publishing inventory. The next eligible probe after the coalescing interval recovers the faster worker. Repeat this transition. | ROUTE-01, ROUTE-05 |
| AC-24 | Submit related agent follow-ups with a session ID or a matching message and tool history. Prefer the same loaded instance even if a faster worker is idle. Unloading invalidates affinity, retained routing state expires, and an elapsed warm wait allows safe rerouting within the original deadline. Unrelated work under the same key can run elsewhere. | AFFINITY-01–05 |
| AC-25 | A low-priority request has no alternate placement while higher-priority active work can move elsewhere next time. Allow the scarce request to queue without interrupting execution. Without that alternate, reject under normal priority rules. | QUEUE-04, ROUTE-02/03; C Q17 |
| AC-26 | Admit higher-priority work. Evict only conflicting lower-priority queued work; preserve the explicit scarcity exception and independent-resource work. Reroute evictions or return overload. | QUEUE-05–07; C Q16/Q17/Q18 |
| AC-27 | Place a flexible high-priority embedding job on a smaller eligible host. When scarce low-priority work arrives at its current host, reserve the scarce next start and advise the ingress to route the next flexible request elsewhere. | ROUTE-01–04; C Q17 |
| AC-27a | Reserve the only worker that can serve a request's documented context requirement. A viable worker that is temporarily busy still counts as an alternate when determining scarcity. Unrelated catalog names and duplicate names for one deployment never confer queue protection. | ROUTE-01–04 |
| AC-28 | A large-model request arrives while small-model work occupies its only host. Finish active work under the approved policy, prevent perpetual backfill, unload safely, and advise ingresses to move future small-model work. | MOVE-01–03, ROUTE-06; C/I/P Q18 |
| AC-28a | Swap two idle managed Basalt endpoints through queued placement and manually unload a resident. Even with disk persistence configured and an unload HTTP endpoint that blocks indefinitely, make zero unload HTTP calls; promptly terminate the owned Windows job and verify process exit and ownership cleanup before loading the replacement. Preserve safety stop and cancellation behavior. RAM conversation reuse within one loaded model is configured outside Mango. | MOVE-01–03; `BasaltSwapChecks`; [contract](../basalt-unload.md) |
| AC-29 | Fail a serving node while its ingress client stays connected. Before client output, retry only after the prior attempt is failed/stopped; partial output prevents retry. Client disconnect before the terminal chat event cancels downstream work and carries no resume guarantee. Closing after the complete `[DONE]` event keeps the completed result, including when the event separator crosses reads or HTTP EOF comes later. | MOVE-04/05, QUEUE-09; C/I Q20/Q29 |
| AC-30 | Make a master-authorized remote model edit while a peer is offline, then reconcile newest-wins state while preserving local safety. Use ordinary labeled controls, keyboard navigation, readable status and responsive progress. | UI-01–08, MODEL-07; C/I Q05/Q23 |
| AC-31 | Check Off, Sparse, Verbose and Everything. Verify client IP provenance, key name but no credential tokens, input-only versus input/output capture, and independently disableable operational logs. | LOG-01–09; C/I Q19/Q24 |
| AC-32 | Collect a day across mixed timezones with an offline peer, repeated collection, a collector failure, and a daylight-saving boundary. Recover missed days from retained records. Verify a peer with more than 10,000 daily records cannot hide another peer's usage, request group, or operational events. Aggregates deduplicate attempts and identify missing data. | LOG-10–14; C/I/P Q25 |
| AC-33 | Enforce byte and age retention, then clear the network while a peer is offline. On reconnect, that peer applies deletion before upload. Exported user copies are not falsely claimed deleted. | LOG-15–18; C/I/P Q25 |
| AC-34 | One authenticated Update clients action queues verified releases for the initiator and reachable eligible peers. An offline peer cannot block them. An unpinned older ingress checks for and installs a verified peer release after its forwarded response finishes, even with daily checks disabled. A pinned node stays on its release. Read verification and install failures locally. | UPDATE-01–04/08–11; C/I Q26 |
| AC-35 | Connect distinct versions in the same protocol cutoff window; reject unsafe communication across a later cutoff in either direction. Do not require a current/previous-version matrix. | UPDATE-05–07; C/I Q27 |
| AC-36 | Review future best-model scenarios without enabling the feature. The catalog retains required information; no hidden classifier runs in ordinary routing. | BEST-01–12; F/I/P Q28 |

| AC-37 | While idle, no periodic full-peer online-map probes occur; local inventory fallback is no more than hourly. Each running node attempts daily reconciliation even when contribution is disabled. | SYNC-06, NFR-03; C Q01/Q22 |
| AC-38 | Identical record versions on Windows and Unix, including legacy digest formatting, avoid a record exchange. A reconciliation ping never schedules a reverse exchange. With simulated time and four active peers reporting mismatches, genuine request hints coalesce to at most one targeted round per peer per ten seconds. Missing known model hosts trigger coalesced full discovery no more than once per ten-second cooldown. | SYNC-06, ROUTE-05; C Q05 |
| AC-39 | In a multi-node network with no reachable peer, refuse key issuance/revocation; allow it with one reachable peer, or in a known singleton. Merge independent key changes and preserve revocations. | KEY-02/09; C Q07 |
| AC-40 | Verify the RAM and VRAM margins apply only to an additional checked load, honor an owner override, and record below-default acknowledgement once per node. | MEMORY-04; Q14 as amended |
| AC-41 | Submit ten requests with one key. Apply actual resource capacity and shared network policy rather than an eight-per-key quota. Queue residence defaults to five minutes and changes under master authority. | KEY-02, QUEUE-08; C Q08/Q21 |
| AC-42 | A future model has several task ratings, while each classified request chooses exactly one configured task keyword. No model loses other ratings when one task is selected. | BEST-08; F Q28 |
| AC-43 | Recover a forgotten master password with the recovery credential. Existing inference keys, peer enrollment, configuration, benchmarks, and logs survive. Old administrative sessions end. Full reset remains a separate explicit action. | AUTH-01/05/07 |
| AC-44 | Load a sole model and forward a valid request under low observed headroom, missing telemetry, stale allocation-failure data, and absent benchmarks. With two non-YOLO models already resident on one provider, forward a valid request to an idle deployment while the other generates. The provider receives the request and its real success or refusal is observable. | MEMORY-01/06, CONTEXT-02/04 |
| AC-45 | Load YOLO model B while YOLO model A is generating. On a provider that supports both residents, verify B loads without waiting, evicting A, or consulting Mango fit, and both run. With a conflicting non-YOLO resident, verify a YOLO request uses an eligible alternate before any local eviction. | MEMORY-07, MOVE-01 |
| AC-46 | With no eligible alternate, send non-YOLO C while YOLO A and B are resident and generating. Verify both outputs finish, the entire YOLO group unloads, release is verified, and only C loads. Send A while C is generating. Verify C completes and unloads, only A loads, then B can join on demand while A generates. Test later queued work, unavailable unload authority, and unresolved release. | MEMORY-07, QUEUE-07, MOVE-01 |
| AC-46a | With a YOLO model resident, simulate six idle minutes with a cold non-YOLO benchmark pending under When convenient. Verify Mango defers the benchmark and keeps the resident. An explicitly requested benchmark can still switch modes under the normal release rules. | MEMORY-07, MOVE-01 |
| AC-47 | Query network capacity from an enrolled peer. Verify the five-minute open and ten-minute client windows with simulated time. Include an unavailable peer, a leech and a contributor with missing GPU telemetry. Verify alias-first recent names, retained history across restart, and the rating fallback. Check that the capacity API omits request details and rating values. | Network activity, December 6 |
| AC-48 | Rate an exact text model deployed on multiple nodes and give its alias a different rating. Query the text capability endpoint from another node. Verify one rated exact name, an independent alias rating, automatic inheritance, and modality-scope enforcement. | MODEL-04/05, Network activity, December 6 |
| AC-49 | Open composite and split Activity views with several contributors and a leech. Verify aligned plots derived from changing observations, visible gaps when peers or metrics are missing, and usable request paths and loaded-model context. Verify token deltas across completions and no rate line across a peer restart. Use two GPUs with the same name and verify that VRAM stays per device. Check responsive contributor tiles and the configured refresh interval. Hide or leave Activity and verify its peer queries stop. Open Requests and verify existing request history remains accessible. | UI-01/09, Network activity, December 6 |
| AC-47 | Install the signed Linux amd64 package on a Debian-based headless host. Verify fresh enrollment starts in Leech. Enable contribution from the service account and confirm a different enrolled peer discovers the model and provider-reported slots and can route scoped requests. Restart Mango and verify its role, enrollment, and provider registration survive. Switch to Leech and verify local serving stops while ingress remains available. | NFR-01, PROVIDER-01–07, API-01–04, RESOURCE-01, UI-02; December 5 owner decision |
| AC-48 | On Mentat NAS, exercise managed load, concurrent embeddings, unload, and recovery after the supervised provider fails. A subsequent embedding request must succeed through an enrolled Mango peer without rebooting the NAS. Confirm the signed updater is enabled and the model can be changed by configuring the provider and refreshing its inventory. | PROVIDER-01–07, UPDATE-01–04; December 5 owner decision |

## Coverage of the original specification

| Original requirement area | Primary record |
| --- | --- |
| Low footprint, WAN connectivity, and broader providers | PRODUCT-02–04; NFR-01–06; NET-01–07; PROVIDER-01 |
| First peer, master password, recovery key, equal peers | AUTH-01–07; SCOPE-02; NET-05 |
| Active joining and leech/contributor roles | NET-01–03; RESOURCE-01–07 |
| External activity, aborts, unloading, local cooldown | RESOURCE-02–07; UI-02 |
| Push index updates, daily refresh, manual refresh | SYNC-01–07 |
| Unsloth, LM Studio, llama.cpp, extensible modalities | PROVIDER-01–07; API-01–05 |
| Coordinated update checks, eligibility, override, mixed versions | UPDATE-01–11 |
| Scoped named keys, three priorities, revoke and propagate | KEY-01–04; LOG-02 |
| Sequential unknown-key pull and anti-abuse limits | KEY-05–10 |
| Public HTTPS inference | PUBLIC-01–04 |
| Endpoint discovery, aliases, capabilities, ratings | MODEL-01–08 |
| Actual served context, short/middle/full benchmarks | CONTEXT-01–04; BENCH-01–06 |
| Cross-format aliases, modality validation, no quality validation | MODEL-02–06 |
| Concurrent clients and per-serving-node queues | QUEUE-01–03 |
| Alternate destinations and cache-aware follow-ups | ROUTE-01; AFFINITY-01–05 |
| Temporary request state and unrelated parallel work | AFFINITY-02–03 |
| Measured co-residency, RAM/VRAM fit, and YOLO group eviction | MEMORY-01–07, MOVE-01, BENCH-03/06 |
| Relocation, unloading small models, ingress route advice | MOVE-01–05; ROUTE-06 |
| Scarce-destination preference and low network traffic | ROUTE-02–05; Q17 |
| Low-priority rejection and higher-priority queue purging | QUEUE-04–07; Q16/Q18 |
| Throughput before priority before FIFO | PRODUCT-05; ROUTE-01–07 |
| Future best classifier, context fit, available/loaded fallback | BEST-01–10 |
| Future best five-minute profile and related-request affinity | BEST-05; AFFINITY-03 |
| Network-wide GUI model settings and local host controls | UI-01–08 and setting-boundary table |
| Verbose, sparse, off; names and request timing metrics | LOG-01–09 |
| Oldest surviving daily collector and on-demand collection | LOG-10–14 |
| Network retention and clearing all saved logs | LOG-15–18 |
| Requirements first, questions together, plan later | Requirements index; SCOPE-11; Open decisions |

## Status before implementation planning

See [Recorded decisions](09-recorded-decisions.md) for the questionnaire and the November 21 boundary. Use the [serving boundary plan](../plan/10-serving-boundary.md) for the implementation and live qualification sequence.


## WebUI repair acceptance, 2026-11-14

The owner-requested interface repair adds UI-09–UI-12. The detailed scenarios and critique traceability are [A01–A17 in the repair plan](../plan/09-webui-redesign.md#acceptance-checks): exclusive routing, responsive layout, no Save controls, concurrent automatic persistence, automatic setup unlock, authority lifecycle, local ownership, direct Serving workflows, consent and calibration, honest telemetry, logging/key/public boundaries, accessibility, brand, packaging and end-to-end node provisioning. Hardware and browser evidence must distinguish exercised behavior from remaining checks.

## Served context persistence regression

Synthetic providers must verify that first profiling and ordinary loads record actual served context; idle unload and restart retain matching observations; a subsequent load refreshes the limit and unknown loaded context clears the old observation. Provider version, deployment artifact, endpoint and effective Mango load configuration changes invalidate reuse. Saved observations include the native load configuration fingerprint and never use architectural maxima or benchmark qualification as served capacity. Cold pooled aliases publish known capacity; per-input capacity belongs to deployments supporting that input. Existing provider validation, idle release and ordinary cold routing remain in force. Idle checks use simulated time.
