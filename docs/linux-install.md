# Mango on Linux

Mango on Linux runs headless in the foreground for use with a service manager. New installations start in Leech and route requests to contributors. The local owner can enable contribution so other peers can use models hosted through this node. The local web interface binds to loopback and the peer listener uses the standard `tailscale0` interface and the `tailscale` command on PATH.

## Build

Download `Mango-linux-x64.zip` from the [latest release](https://github.com/kristopher-miles/Mango/releases/latest) for a Debian-based amd64 host. To build from source, use the SDK in `global.json` and run this from the repository root.

```sh
dotnet publish src/Mango/Mango.csproj -p:MangoLinux=true -c Release -r linux-x64 --self-contained -o out/linux-x64
```

Copy the entire output directory to the Linux host and run `chmod +x Mango` if the transfer dropped the executable bit. Use `linux-arm64` for a glibc-based ARM64 target. Self-contained builds include the .NET runtime.

## Join an existing network

1. Connect the host to the same Tailscale network as an existing Mango peer.
2. On an existing Mango node that supports pairing, open **Network → Computers**, unlock administration, and select **Pair a computer** in the panel header.
3. With Mango stopped on Linux, run the following under the account that will run the service. The issuer must remain reachable over Tailscale. A code for the default IPv4 peer port is 40 characters and expires after one use or one hour. Codes for custom ports or IPv6 carry a few extra characters.

```sh
./Mango --data-dir "$HOME/.local/share/Mango" --pair 'PASTE_CODE_HERE' --name mini-server
./Mango --headless --data-dir "$HOME/.local/share/Mango" --port 53781
```

Older peers can enroll a Linux node with `--join 100.64.0.10:53781 NETWORK_GUID` in place of `--pair`. This prompts for the master password or accepts one line on stdin. The peer's `/peer/info` endpoint reports its `identity.id`.

For a custom Tailscale listener port, pass the same `--peer-port` to both commands. Restarting with the same data directory preserves membership. Run `./Mango --data-dir "$HOME/.local/share/Mango" --url` as the service account to open the authenticated local interface. Treat that URL as a local session credential.

Use the same account, data directory, and PATH on every restart. Start after Tailscale. Keep the data directory at mode `0700` and protect its backups. It contains membership and provider credentials. Linux stores provider tokens in the owner-only provider snapshot.

## Serve models headlessly

Run your model server as a separate service under the same unprivileged account as Mango when practical. For a boot-time provider, enable its service and configure a restart policy such as `Restart=on-failure`. Bind it to loopback. Register it using a matching provider profile, such as `llamaRouter` for llama.cpp router with managed HTTP load and unload or `generic` for the [Mango Generic provider contract](generic-provider.md). Mango also supports launching an authorized single-model `llama-server` with absolute executable and GGUF paths. Managed Strata's built-in process integration is available on Windows.

From the Mango service account, patch the role over the local control socket. Starting the service or pairing on the command line leaves the node in Leech until you enable it.

```sh
printf '%s\n' '{"changes":{"role":"contributor"},"expected":{"role":"leech"}}' |
  ./Mango admin --data-dir /var/lib/mango/data settings patch --stdin
```

Use the [admin CLI](admin-cli.md) with an authenticated network session to register the provider. This example assumes a llama.cpp router at the given loopback address.

```sh
./Mango admin --data-dir /var/lib/mango/data login
printf '%s\n' '{"profile":"llamaRouter","mode":"managed","address":"http://127.0.0.1:8080"}' |
  ./Mango admin --data-dir /var/lib/mango/data providers set --stdin
./Mango admin --data-dir /var/lib/mango/data providers list
```

Configure the model and concurrency in the model server. Mango discovers the model and the reported slots. After a model change, refresh provider inventory if the provider does not send an inventory event. Use an embeddings-scoped inference key on an enrolled peer to verify `GET /v1/models` and `POST /v1/embeddings`.

Mango reads Linux RAM and CPU activity from `/proc`. GPU activity attribution and memory telemetry depend on the driver. Mango uses available NVIDIA NVML and AMD sysfs counters and reports unavailable readings in Resources. Missing telemetry leaves normal inference and sole-model loads available. Checked co-residency requires comparable RAM and per-device VRAM evidence.

## Managed systemd updates

Create a private install directory writable by the Mango service account and a separate private data directory. Extract the initial release under a name with the pattern `release-VERSION-32_LOWERCASE_HEX_DIGITS`, make its `Mango` executable, and write that directory's basename to the install directory's `current` file. For example, the contents of `/var/lib/mango/install/current` could be `release-0.0.18-3fb62b781eb245beaabd6de97a85a918`. Put `run-linux-managed.sh` at a stable path outside the selected release.

An example systemd service for the `mango` account:

```ini
[Unit]
Description=Mango model network
After=network-online.target tailscaled.service
Wants=network-online.target

[Service]
User=mango
Group=mango
ExecStart=/bin/bash /opt/mango/run-linux-managed.sh /var/lib/mango/install /var/lib/mango/data --port 53781 --peer-port 53781
Restart=always
RestartSec=3

[Install]
WantedBy=multi-user.target
```

Use the enrolled data directory. Enable the unit with `sudo systemctl enable --now mango.service`. The launcher needs systemd to start it after a clean update handoff. As the service account, run `Mango admin --data-dir /var/lib/mango/data updates enable` and verify `updates status`. Keep **Pin this version** off to receive [fleet updates](releases.md#update-the-fleet). [systemd.service reference](https://www.freedesktop.org/software/systemd/man/latest/systemd.service.html).

Run the Linux smoke check with `bash tests/linux-leech-smoke.sh out/linux-x64/Mango` from a Linux environment with Python 3 and curl. It uses an isolated data directory, checks the default role, and exercises a local managed embedding fixture.
