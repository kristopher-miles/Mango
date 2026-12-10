# Install Mango on Windows

Mango ships as a Windows x64 ZIP with the .NET 10.0.15 runtime and browser UI. Windows 11 Pro x64 was used for release qualification.

## Launch

Extract `Mango-win-x64.zip` into a new folder you own, such as `%LOCALAPPDATA%\Programs\Mango`. Run `Mango.exe` to open the local browser UI and notification-area icon. Closing the browser leaves the host running. Use the tray menu to reopen the UI, change the local contribution preference, or quit.

Windows requires a registered Mango icon in the notification area. If Windows puts it in the hidden-icons area, open the arrow beside the clock. Run `Mango.exe --background` to start with the icon and leave the browser closed. Older launch commands that use `--headless` also start the tray host on Windows. Mango stops serving if Windows loses the icon and Mango cannot restore it.

In PowerShell, pipe console output from the Windows executable when asking for the local session URL or stopping the process.

```powershell
$session = .\Mango.exe --url | Select-Object -First 1
.\Mango.exe --quit | Out-Null
```

The session URL contains a temporary bearer in its fragment. Keep it private. The default installation uses `http://127.0.0.1:53781` for the browser and `http://127.0.0.1:53781/v1` for local inference with a scoped key. **System → Startup** registers the executable for the current Windows user and uses the saved contribution and resource settings. Isolated runs can supply `--data-dir <private directory>` with each command. Startup registration uses `%LOCALAPPDATA%\Mango`.

## Join and serve

1. Install Tailscale on each participating Windows host and sign in to the same tailnet. Verify the address under **Network → Computers**. Mango uses tailnet port `53781` by default. [Tailscale Windows installation](https://tailscale.com/docs/install/windows)
2. Create a network on the first node and keep its recovery record privately. On another node, discover the first peer or enter its address and exact network ID. Join with the master password. Both Create and Join use the password just entered to unlock administration for ten minutes and open **Serving**. The sidebar always shows lock state and expiry. An enrolled node reuses its node credential after restart.
3. In **Serving**, choose the profile for your existing LM Studio, Unsloth Studio, Unsloth run, llama.cpp server, or Generic endpoint. Enter the server origin and any provider bearer, then connect. Attached mode uses the provider without granting Mango lifecycle authority. Managed mode enables the supported load and unload operations. Launching a managed llama-server also needs its local executable and GGUF paths. Keep LM Studio automatic model switching disabled for already-loaded workflows and use `unsloth run --disable-tools` for Unsloth run.
4. Configure the model and enable **Contribute this computer**. The provider owns sole-model startup and inference capacity. If you configure several models to be resident together, use matching RAM/VRAM measurements or local overrides for checked loads, or [enable YOLO](yolo.md) for the models that may share native capacity. Older releases can still show the previous qualification prerequisites. See the [serving boundary](requirements/09-recorded-decisions.md#serving-boundary--november-21-2026) for the policy pending rollout.
5. Open **Network → Keys** to issue a scoped inference key; use the sidebar's Unlock control if the administration session has expired. Use `Authorization: Bearer <inference-key>` on the allowed `/v1` endpoints. Public HTTPS is opt-in. To enable it, point an HTTPS reverse proxy at the dedicated loopback upstream shown under **Network → Public access**, with request and response streaming enabled. Configure a trusted proxy address only if the proxy replaces client-supplied forwarding headers with the observed client address. Test the configured HTTPS origin in Mango and verify external reachability from outside the tailnet. [Tailscale Funnel option and prerequisites](https://tailscale.com/docs/features/tailscale-funnel)

For Strata Desktop or Terminal, prepare a model before connecting. Select **Strata** in Serving to let Mango launch the private runtime. [Strata setup and resource limits](usage.md#serve-a-prepared-strata-model)

Password recovery uses the recovery record to replace the master password while preserving inference keys and logs. Full network reset invalidates keys, clears managed log history and requires peers to reenroll. It preserves reusable model settings and benchmarks.

## Repair the Windows firewall for Mango

If a node answers a Tailscale ping but its Mango TCP port times out, open the local Mango dashboard on that Windows computer. Go to **System → Ports → Repair Windows firewall** and approve Windows administrator access. The equivalent same-user command is `Mango.Cli.exe admin firewall repair`.

Mango uses the installed executable, the active Tailscale adapter, and the running peer port. It prepares an inbound TCP rule scoped to Mango and the Tailscale address ranges. When a broad local Mango TCP deny conflicts with that rule, Mango preserves the deny for traffic outside the peer listener. Windows organization policy still governs whether local rules apply. Repeat the repair if the peer port or Tailscale adapter changes.

From another enrolled node, confirm the repaired node responds at its Tailscale address on the peer port. Then run **System → Updates → Update clients** and check the node's reported state.

## Replace or remove the package

If you installed v0.0.1, replace it manually once to get the updater. Quit Mango and extract the new ZIP into a fresh folder. Reenable **Start Mango when I sign in** from the new executable if its path changed. Keep the application in a dedicated, writable folder on a local drive, and keep its data directory separate.

In **System → Updates**, click **Update clients** to roll out a signed release to the enrolled network. Mango also checks for a newer version it sees while forwarding inference. It verifies the publisher signature and the ZIP, then installs a compatible release after active inference finishes. **Pin this version** pauses all managed updates and is off by default.

Use **Check for updates** to update this computer immediately, or opt in to **Check for safe updates daily** for scheduled polling. See [fleet rollout and verification](releases.md#update-the-fleet).

Mango keeps the previous program folder next to the updated installation. If the replacement cannot start, Mango attempts to restore the previous folder and records the result in `update-result.json` in the data directory. Keep a backup of the data directory before manually crossing a cutoff. Restore an older binary only when it can read the saved data.

To uninstall, disable **Start Mango when I sign in**, quit Mango, and remove the extracted program folder. Mango settings and logs live in the separate data directory. Use **Clear logs** or **Full network reset** for their documented effects. Provider applications and weights live in their own locations.
