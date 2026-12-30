# Manage a Mango node from the terminal

Use `Mango admin` on Linux and macOS or `Mango.Cli.exe admin` from the Windows package. `Mango admin --help` lists the commands. You can run the CLI from any computer on the same tailnet with permission to reach the target's Mango port. The target must be enrolled and running a Mango build that supports the CLI.

For macOS build and installation instructions, see [macOS contributor and ingress](macos-install.md). The same binary supports the remote CLI via `Mango admin --target ADDRESS`.

## Get a login code

In the Mango browser console, unlock network administration and open **Network → Computers and queue**. Select **Get login code** in the **Network computers** header and copy the code from the dialog.

The 27-character code works once across the Mango network. Choose the computer to manage when signing in. The computer that issued the code must remain reachable while you use that session.

You can also generate a code from the terminal:

```sh
Mango admin --target 100.64.0.10 login
Mango admin --target 100.64.0.10 status
Mango admin --target 100.64.0.10 access issue
```

`login` reads the regular Mango master password from a hidden prompt or one line of stdin. `access issue` returns the code and its ID. Give the recipient the code. The recipient chooses their target and runs:

```sh
Mango admin --target 100.64.0.10 login --code
Mango admin --target 100.64.0.10 status
Mango admin --target 100.64.0.10 logout
```

The code signs the recipient into their chosen node with the same Mango permissions as a password login. It expires in ten minutes by default. An optional number of minutes from 1 to 60 follows `access issue`. Both login methods open a ten-minute session. On the issuing node, `access list` shows code IDs and whether they were redeemed, and `access revoke ID` cancels the code and the session it opened. Losing or restarting the issuer clears its codes and sessions. Operations such as removing a peer, changing the network password, or sharing updates still affect the Mango network.

On the target, run the CLI as the service account and use `--data-dir PATH` in place of `--target` to connect through the local control socket. A new local installation can use `network create --stdin` with a JSON object containing `name` and `password`. The local `network recover --stdin` command takes `recoveryRecord` and `newPassword`. Use the normal `--pair` launcher option to enroll a fresh installation. Pairing codes identify the issuer and intended network and can enroll a node for one hour. They are separate from admin login codes.

## Updates

```sh
Mango admin --target 100.64.0.10 updates status
Mango admin --target 100.64.0.10 updates enable
Mango admin --target 100.64.0.10 updates check
```

`updates enable` and `updates disable` turn daily polling on and off. `updates defer` and `updates resume` pause or resume the daily schedule. `updates pin` pauses all managed updates on the target, and `updates unpin` restores eligibility. From the local owning account, `Mango admin updates check` and `Mango admin updates share` use the local control session. A remote target requires a Mango admin login on that target.

On Linux use the [managed systemd launcher](linux-install.md#managed-systemd-updates). The node requires signed packages for its OS and architecture from the Mango release feed. It stages compatible releases before draining inference, and the launcher keeps the previous build if the new one fails its startup check. Read `updates status` for the current result.

On a Windows Mango host, run `Mango.Cli.exe admin firewall repair` to apply the standard Tailscale-only firewall configuration after approving Windows administrator access. [Windows firewall repair](windows-install.md#repair-the-windows-firewall-for-mango)

## HTTPS inference

Mango exposes a loopback inference upstream. Its reverse proxy handles TLS and the external hostname. If using Tailscale Serve, configure the endpoint on the target and use a free HTTPS port if the node already serves something else. [Tailscale Serve reference](https://tailscale.com/docs/reference/tailscale-cli/serve).

```sh
# On the target, under an OS account allowed to configure Tailscale
sudo tailscale serve --bg --https=443 http://127.0.0.1:53782

# On an admin workstation
Mango admin --target 100.64.0.10 https enable https://node.example.ts.net 53782
Mango admin --target 100.64.0.10 https status
Mango admin --target 100.64.0.10 https check
```

For an internet-facing hostname, point your HTTPS reverse proxy to the same upstream. Only routes for inference reach that upstream. Clients use a Mango inference key. Turn the upstream off with `https disable`. Use `https set --stdin` to supply `enabled`, `port`, `httpsOrigin`, and `trustedProxy` for a custom proxy configuration.

## Webchat hosting

Run `Mango admin webchat status` to see the listener origin, available network addresses and saved settings. On the owning node, `Mango admin webchat set --stdin` takes a JSON object with `expected` copied from the current settings and `settings` containing the new values. For a fresh installation, the following body enables localhost hosting.

```json
{
  "expected": {"mode": "off", "port": 53783},
  "settings": {"mode": "localhost", "port": 53783}
}
```

The browser offers the same controls on the Webchat tab. [Hosting modes and browser storage](usage.md#webchat)

### Public website behind an HTTPS proxy

Use a dedicated HTTPS hostname. On any enrolled node the **Public website · Reverse proxy** mode binds the Webchat port only on IPv4 loopback. You can configure an off or already proxied listener with an authenticated remote admin session. LAN and local certificate changes remain local-only.

1. Run `Mango admin --target ADDRESS webchat status`. Copy the entire current `settings` object into `expected` below. Save the JSON with your own hostname.
2. Run `Mango admin --target ADDRESS webchat website --file website.json`. One process has one Webchat port. Additional comma-separated hostnames share its limits. Other nodes can serve their own sites independently.
3. Run `Mango admin --target ADDRESS webchat check`. Expect `lockedPage` and `requiresKey` both true. This checks the upstream only. Log out with `Mango admin --target ADDRESS logout`.

```json
{
  "expected": {"mode":"off","port":53783},
  "settings": {"mode":"proxy","port":53783,"website":{
    "hosts":"chat.example.com","requestsPerMinute":60,"concurrentRequests":4
  }}
}
```

Configure the site's reverse proxy on the same machine to forward the whole origin to `http://127.0.0.1:53783`. Preserve the public Host, overwrite X-Forwarded-Proto with `https` on the TLS listener and X-Forwarded-For with a single verified client IP. Keep Authorization, streaming and cancellation intact. Disable caching and request/response logging of sensitive content. Use request and connection limits at the public edge. Keep peer, control, provider and unrelated inference ports private. For example, this [Caddy site](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy) can be added to an existing Caddyfile.

```caddyfile
chat.example.com {
    reverse_proxy 127.0.0.1:53783 {
        header_up Host {host}
        header_up X-Forwarded-Proto https
        header_up X-Forwarded-For {remote_host}
    }
}
```

Test over public HTTPS. Expect a key prompt at `/`, 401 at `/v1/models` without a key, and 404 at `/api/local/settings`, `/peer/info` and `/v1/network/capacity`. Test a normal scoped request. To turn it off remove the proxy route, read fresh settings and repeat the update with `"settings":{"mode":"off","port":53783}`. The separate HTTPS inference upstream uses its own port and settings.

## Other commands

Use `--stdin` or `--file PATH` to send JSON to a command. The CLI prints JSON results on stdout and errors on stderr. Sensitive input belongs in a private file or stdin. Commands use the same inputs and validation as their matching Mango web controls.

| Area | Commands |
| --- | --- |
| Node status and configuration | `status`, `scheduling`, `settings show`, `settings patch`, `settings port`, `settings startup` |
| Network and enrollment | `network discover`, `network refresh`, `network queue`, `network remove ID`, `network password`, `network reset`, `pair issue` |
| Inference keys | `keys issue`, `keys revoke ID` |
| Provider and model controls | `providers list`, `providers set`, `providers remove ID`, `providers stop ID`, `providers refresh`, `providers serving ID`, `providers select`, `models set`, `models serving ID`, `models yolo ID`, `models ratings`, `models load`, `network model`, `network provider` |
| Resources and logs | `resources status`, `resources budget`, `resources benchmark`, `resources benchmark-missing`, `resources release`, `logs show [YYYY-MM-DD]`, `logs export YYYY-MM-DD`, `logs settings`, `logs collect`, `logs clear` |

Windows, Linux and macOS contributors use the same provider and model commands. Change the contribution role with `settings patch` from the owning host through the local control socket. See the [Linux contributor setup](linux-install.md#serve-models-headlessly) and [macOS contributor setup](macos-install.md#serve-local-models). OS service lifecycle, reverse proxy setup, and host recovery use the target's ordinary OS administration.

Examples of JSON inputs:

```sh
printf '%s\n' '{"port":53790}' | Mango admin --target 100.64.0.10 settings port --stdin
printf '%s\n' '{"changes":{"activityMonitoring":false},"expected":{"activityMonitoring":true}}' |
  Mango admin --target 100.64.0.10 settings patch --stdin
printf '%s\n' '{"waitSeconds":60}' | Mango admin --target 100.64.0.10 network queue --stdin
printf '%s\n' '{"name":"chat","scopes":["chat"],"priority":"normal","neverExpires":true}' |
  Mango admin --target 100.64.0.10 keys issue --stdin
Mango admin --target 100.64.0.10 logs export 2026-11-21 > mango-logs.zip
```

## Clear retained network logs

Sign in with `Mango admin login`, then send `{"confirm":true}` to `Mango admin logs clear --stdin`. This permanently clears retained logs and payloads across the enrolled network. Models, provider settings, keys, and enrollment are preserved. The command reports pending nodes. Offline nodes apply the same deletion when they reconnect, before their older logs can be collected.
