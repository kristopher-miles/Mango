# macOS contributor and ingress

Mango on macOS can serve local providers and route inference on an existing Mango network. It uses the standard Tailscale app, or the `tailscale` executable on PATH if the app is installed elsewhere. Mango intersects the addresses reported by Tailscale with the active `utun` interfaces before binding. The local web interface binds to IPv4 loopback. The separate Tailscale service carries peer and inference traffic, including Mango's authenticated remote admin protocol.

New installations default to Leech. Only the local owner can enable Contributor. Mango preserves that choice across restarts and reports temporary activity withdrawal separately. Managed [Generic HTTP providers](generic-provider.md) use the standard installed-model inventory, exact instance IDs, load and unload operations. Chat, embeddings, decision, image, transcription and speech routes, media inputs and reported reasoning efforts use the same contracts as other contributors. The adapter and inference engine are installed and supervised separately; Mango does not launch a Generic server.

## Serve local models

On the enrolled Mac, request a Generic provider intent through unlocked network administration, then locally approve it as Managed and enter its bearer token. Use the provider's loopback origin, for example `http://127.0.0.1:12491`. Tokens stay in the Mac's owner-only provider snapshot (`0600`) inside its private data directory (`0700`); they are not shared with peers. Refresh inventory and enable Contributor from the owning account. The CLI equivalent for the role is:

```sh
printf '%s\n' '{"changes":{"role":"contributor"},"expected":{"role":"leech"}}' |
  "$mango" admin --data-dir "$state_dir" settings patch --stdin
```

Keep the provider adapter running under the Mango owner's account, and keep its engine workers, including Splash, as live descendants. Mango resolves the loopback TCP listener with `/usr/sbin/lsof` and follows Darwin process identities through all descendants. CPU use by the adapter and its engines counts as Mango work. Missing or ambiguous listener ownership, unreadable workers, PID reuse and changing worker sets produce an explicit telemetry gap while counters settle. Reparented or independently launched engines cannot be attributed through this tree.

Mango observes native CPU and RAM counters and reads optional IOKit GPU driver statistics and per-client accumulated GPU time. External GPU use excludes the provider tree when the driver exposes complete, stable per-client counters. Drivers without those counters show unavailable GPU attribution; Mango continues with measured CPU and provider evidence, without treating total GPU use as external work. Apple unified GPU memory belongs to the RAM pool and is not counted again as dedicated VRAM. Validate the actual Mac/driver combination locally before relying on GPU-only activity protection.

macOS can deny BSD process metadata for system GPU clients even when IOKit reports their counters. With the managed worker tree fully attributed, Mango counts those clients as external using stable device, unique IOKit registry entry and owner PID identities. Managed workers still require their process identities. Duplicate ownership, a changed registry entry or PID, readable process start changes, metadata transitions, counter rollback and missing driver evidence produce gaps until fresh stable observations are available.

Sustained measured external CPU or GPU activity uses the owner's thresholds, unloads managed residents through HTTP, and enters the configured quiet cooldown. Contribution resumes after quiet time; an unresolved provider operation still fences conflicting work. RAM and VRAM pressure do not trigger activity withdrawal. Switching to Leech stops local serving while keeping ingress available.

## Build and install

From the repository root, use the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) version in `global.json`:

```sh
dotnet publish src/Mango/Mango.csproj -p:MangoPortable=true -c Release \
  -r osx-arm64 --self-contained -o artifacts/osx-arm64
file artifacts/osx-arm64/Mango
```

Use `osx-x64` for an Intel build. Keep the full publish directory together, including `wwwroot`. The self-contained build includes .NET. For fleet updates use a [signed release](releases.md) with the managed launcher below.

```sh
install_dir="$HOME/Library/Application Support/Mango App"
state_dir="$HOME/Library/Application Support/Mango"
ditto artifacts/osx-arm64 "$install_dir"
install -d -m 700 "$state_dir"
mango="$install_dir/Mango"
```

## Enroll and launch

1. Connect Tailscale under the macOS account that will run Mango. Check its Tailscale IP against the addresses reported by `ifconfig`.
2. On a reachable, enrolled Mango peer, open **Network → Computers**, unlock administration, and choose **Pair a computer**. The code enrolls one node and expires after an hour. Use a distinct name for the Mac.
3. With Mango stopped, read the code at Mango's hidden prompt. The same option accepts one line on stdin from a private local file when automating it. Keep the session URL, pairing code, and inference keys out of logs and command arguments.

```sh
"$mango" --data-dir "$state_dir" --pair - --name macbook-mango
"$mango" --data-dir "$state_dir" --headless --port 53781 --peer-port 53781
```

For an older peer, substitute `--join TAILSCALE_IP:53781 NETWORK_UUID` for `--pair -`. This uses the master password at a hidden prompt or one line on stdin. For a custom peer port, pass the same `--peer-port` during enrollment and launch. The foreground command is also the command to use from a per-user macOS service manager. Preserve the user account, data directory, and PATH when launching it. The state directory must have mode `0700`. Its credential snapshots are created with mode `0600`. Keep backups private.

From a second terminal using the same account and paths, run `"$mango" --data-dir "$state_dir" --url` to get the authenticated local browser URL. Treat its fragment as a session credential. Run `"$mango" --data-dir "$state_dir" --quit` to stop the host. See [admin CLI](admin-cli.md) for local and remote management.

## Managed updates

Create a private installation root and extract the signed `Mango-osx-arm64.zip` or `Mango-osx-x64.zip` into a directory under that root named `release-VERSION-32_LOWERCASE_HEX_DIGITS`. Make `Mango` executable with `chmod 700 Mango`. Write the directory's basename to the root's `current` file. Copy `run-macos-managed.sh` to a stable path outside the release folders.

Use a per-user LaunchAgent with `KeepAlive` to run `/bin/bash /absolute/path/run-macos-managed.sh INSTALL_ROOT STATE_DIR --port 53781 --peer-port 53781`. Pass each argument separately in `ProgramArguments`. Reuse the existing state directory and ports if migrating an enrolled node. The launcher starts the staged release on its next launch, checks readiness and restores the previous build if startup fails. See [fleet updates](releases.md#update-the-fleet).

## Verify

- Use `lsof -nP -a -p PID -iTCP -sTCP:LISTEN` and `ifconfig` to check that Mango owns the loopback admin socket and sockets for the verified Tailscale addresses. Unauthenticated `/api/local/settings` returns 401 on loopback and 404 on the Tailscale port. Unauthenticated `/peer/ping` returns 401 on Tailscale. After enrollment, `GET /peer/info` on the Tailscale port reports the enrolled node and protocol window.
- For live routing qualification, use a chat-scoped inference key and an enabled shared model alias. Submit one normal and one streamed OpenAI-compatible request to the Mac's `/v1/chat/completions`. Check the Mac's scheduling history for the request, attempt, and serving peer. Check the stream reaches `[DONE]`. Keep credentials local and record the model, request ID, route and elapsed time.
- For idle qualification, run the simulated-timer check below. Tailscale address-change notifications trigger a refresh. A healthy Mac transport has a five-minute local status fallback. An unbound listener retries every three seconds. Daily and change-driven peer reconciliation remain active.

```sh
dotnet run --project tests/Mango.Tests -p:MangoPortable=true -c Release -- --leech-idle-checks
```

Run `--mac-contributor-checks` for deterministic process-tree and GPU accounting fixtures plus simulated activity yield, HTTP unload, quiet resume and manual Leech. On macOS that command also reads native Darwin/IOKit observations twice without an idle wait, checks RAM and the current process identity, and reports GPU availability. The host test suite also exercises Generic media and reasoning forwarding. Validate actual provider descendants and driver counters on the Mac; the fixture tests run on any supported development host.
