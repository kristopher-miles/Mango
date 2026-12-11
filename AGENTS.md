# Mango project rules

Mango is a bridge between model hosting programs. The hosting program decides whether it can serve a valid request. Mango owns the public API contract, authorization and key scopes, operator serving settings, queue priority and deadlines, benchmark occupancy, and attempt ownership. Provider capabilities inform routing. Try an eligible idle worker for an independent request before queueing it behind a busy alias worker. Preserve one execution owner and the client's original deadline across reroutes.

## Agent workflow

- Use simulated timers for all idle tests, including release qualification. Never run realtime idle tests.
- Start Mango repairs without waiting for current network work to finish. Repairs take priority. Taking network clients offline is acceptable and preferred when it helps the repair proceed.
- Work in the primary branch. Create another branch only when the user explicitly requests it.
- Fix reported bugs in Mango itself. Use client-specific investigation to gather evidence for the product fix. A repair is complete after releasing the Mango fix and updating the affected client through Mango's ordinary update process.

## Live Mango network access on NucBox_M6Ultra

- Vee explicitly authorizes Codex to use the saved Mango network master password without asking again when testing Mango changes on the live network or deploying and verifying a Mango release. Use it only for the enrolled Mango network and the authorized task.
- For one-time setup or password rotation, run `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File .\scripts\mango-network-login.ps1 -Save` from this checkout in an interactive terminal under Vee's account. Enter the password at the masked prompt. The script stores it in `secrets/mango-network-password.dpapi`, which Git ignores. Windows DPAPI ties the file to Vee's Windows profile on this host.
- To unlock from Codex, run `./scripts/mango-network-login.ps1` on the same host and account. The installed CLI is `$env:LOCALAPPDATA/Programs/Mango/Mango.Cli.exe`. For a remote node, add `-Target <known-Mango-Tailscale-IP[:port]>` and use the same `--target` for subsequent CLI commands. The script passes the password directly to Mango on stdin and opens the normal ten-minute admin session. Follow [the admin CLI guide](docs/admin-cli.md) and [the release workflow](docs/releases.md). Run `admin logout` through the same CLI and target when finished.
- Keep the password out of chats, command arguments, environment variables, logs, and Git. Use the script instead of inspecting or printing the credential. If the password rotates, Vee runs setup again. Remove the ignored credential file to disable unattended login.

## Host activity and model residency

- Only an explicit local owner action can change the contribution role. Report temporary serving pauses and their reasons in the local UI and peer catalog. Keep the reported role equal to the owner's setting. Leech mode applies to the whole node, including YOLO deployments, while ingress still routes requests.
- Windows and Linux installations default to Leech. Headless Linux contribution uses the shared provider protocols, admission rules, and update flow, with provider models and slots discovered at runtime.
- Sustained external CPU or GPU activity makes a contributing node yield to the user and enter its configured quiet cooldown. Attribute provider inference and benchmarks to Mango where observable. CPU and GPU utilization drive activity detection. RAM, VRAM, and commit pressure do not cause withdrawal. A failed release during activity protection is diagnostic. Resume eligible serving after the quiet interval and require settlement for operations that conflict with actual unsettled work.
- Start each Mango process with the saved owner role and fresh provider observations. Never persist or restore automatic serving blocks, cooldowns, release faults, or prior-process settlement fences.
- Check RAM and per-device VRAM only before an additional non-YOLO model load would leave multiple models resident under the owner's co-residency policy. Use comparable native or measured requirements or explicit owner overrides. Count load peaks and resident memory once. If fit cannot be established, use an eligible alternate or the normal wait-and-swap path for an authorized local load. Send sole-model loads and valid requests to loaded models to the provider. Benchmark completion, resource estimates, and stale allocation faults are never ordinary serving requirements.
- When a legitimate request would wait for conflicting work or require a model swap, first try an eligible alternate node. If none can serve it, wait for the conflicting requests to finish, unload only the residents required for the new load using authorized lifecycle operations, verify release, then load and serve the requested model. Apply the same sequence in both directions between YOLO and non-YOLO. Keep later conflicting work from prolonging an admitted switch under the queue rules.
- Evict resident YOLO models as a group after the last active request in the group finishes. Load only the requested model after a switch. On later YOLO requests, load each additional YOLO model as needed alongside resident YOLO models, without Mango's memory fit check or waiting for their requests to finish, when the provider supports and accepts that load.
- Keep the resident resource mode during background benchmarks scheduled by When convenient. Defer a benchmark that would switch modes and evict resident deployments.

Use [the recorded boundary decision](docs/requirements/09-recorded-decisions.md#serving-boundary--november-21-2026) and [acceptance requirements](docs/requirements/06-acceptance-and-coverage.md) when changing serving, routing, benchmarks, or host activity. Update the rules and acceptance cases together when the owner changes the boundary.
