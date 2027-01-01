# Use Mango on Windows

The November 21 [serving boundary](requirements/09-recorded-decisions.md#serving-boundary--november-21-2026) is the current policy. Public release v0.0.23 includes the serving changes and the cold-start routing fix. Earlier releases can still show the previous resource qualification and benchmark controls.

## Install the Windows package

Build `dist/Mango-win-x64.zip` from PowerShell 7 using the SDK pinned in `global.json`. The ZIP includes the Windows x64 runtime, static UI, and installation guide. [Windows install and removal](windows-install.md)

```powershell
./scripts/package-windows.ps1
```

The script prints the archive path and SHA-256. Use `-Dotnet <full path>` if the pinned SDK is outside `PATH`. The package uses fixed archive timestamps, ordinal entry order, and pinned runtime 10.0.15. Use the same Windows tooling and source for repeat builds.

## Build and run from source

Install the .NET 10 SDK pinned in `global.json`. From PowerShell at the checkout root, build, run the host checks, and launch the desktop app.

```powershell
dotnet build -c Release
dotnet run --project tests/Mango.Tests -c Release
Start-Process .\src\Mango\bin\Release\net10.0-windows\Mango.exe
```

The host runs in the Windows notification area. Open Mango from its tray menu or launch the app again. Closing the browser leaves the host running. The tray menu also switches the local role preference and quits Mango. The Windows startup control in the browser can register the tray host for the current user's next login.

Leeches and idle contributors show the mango logo. When this computer serves a request, the icon shows three bars, one for each of the last three two-second intervals. The newest interval is on the right. A dash means no slots were in use, a half bar means some were busy, and a full bar means all were busy. Hover over the graph to see the latest peak percentage. Mango counts requests running here against the slots on loaded, enabled models. Queued requests, benchmarks and requests forwarded elsewhere do not count. The logo returns after three empty intervals.

Use the DLL with `dotnet` for console commands. Run `--url` from a second shell to get a temporary local browser session URL. Keep that URL private while the host is running. Stop the host with Ctrl+C in the first shell or `--quit` in a second shell.

```powershell
dotnet .\src\Mango\bin\Release\net10.0-windows\Mango.dll --headless
dotnet .\src\Mango\bin\Release\net10.0-windows\Mango.dll --url
dotnet .\src\Mango\bin\Release\net10.0-windows\Mango.dll --quit
```

Settings live in `%LOCALAPPDATA%\Mango`. With that directory, Mango listens at `http://127.0.0.1:53781` by default. Configure inference clients on this machine with `http://127.0.0.1:53781/v1` and a scoped inference key from **Network → Keys**. If a listener cannot take its port at startup, Mango opens **System → Node port**. Choose another port and restart Mango to use it for both local and Tailscale connections, then update your client's base URL. For isolated runs, pass `--data-dir <private directory>` to each command. Without a saved node port, isolated runs pick an available loopback port, and `--port <port>` can select an explicit one. Windows startup registration uses the default data directory.

If the primary settings file is unreadable, Mango reports recovery from the last good snapshot in the browser. A subsequent settings change retains the unreadable file as `local-settings.json.invalid-*`. If neither copy is usable, check `startup-error.txt` in the data directory. This diagnostic also reports startup binding failures.

## Find your way around

Mango opens on **Overview**, with contribution, current work, and a ten-minute local resource plot. The **This computer** card shows the Tailscale inference API URL when this computer is enrolled and listening. Click the URL to copy it, or double-click it to open **Network → Keys**. The **Keys** link opens the same page. Administration stays in its current lock state, and clients still need an inference key.

Resource history starts when the view opens; missing counters and gaps are labeled. Total CPU and GPU activity are distinct from the external activity used by protection. GPU utilization is the busiest reported engine; integrated GPU memory is shared RAM.

The fixed navigation opens **Overview**, **Serving**, **Activity**, **Requests**, **Network**, **Protection**, and **System**. Related settings use tabs. Only the current page scrolls. Preferences update automatically: text fields after a short pause or when you leave the field, switches and selections immediately. There are no Save buttons. Inline status distinguishes updating, incomplete, failed, and changed-elsewhere values. Failed drafts stay in this tab, with a sidebar link to unfinished changes; review conflicts or retry after correcting the problem. Closing or reloading with unfinished changes warns before discarding them.

Click the closed lock in the sidebar to unlock network administration for one hour. Click the open lock to revoke this tab’s access immediately. Reloading the page or restarting Mango locks administration. Local protection and provider credentials remain local controls.

An open tab reconnects after a Mango update or restart on the same port. It renews its local session hourly and keeps the credential in the tab’s session storage. Mango saves only a verifier for up to 24 hours after renewal. If that window has elapsed when Mango restarts, open Mango again from the tray.

## Webchat

Open **Webchat** on the node, choose the hosting mode, then start the listener. Hosting defaults to **Off**. Both leeches and contributors can host. **Localhost** serves the browser on this computer. **Local network · HTTP** binds to the selected private IPv4 interface and sends requests and bearer keys in cleartext. **Local network · HTTPS** takes a PEM certificate and matching private key readable by the node. Use a certificate trusted by the client's browser with a matching IP or DNS name. The default Webchat port is 53783. The external-link button opens the standalone workspace at the listener address.

For LAN access, choose the Ethernet or Wi-Fi address on the same network as your other devices. Mango suggests the only adapter with an IPv4 gateway when there is one. If several networks are possible, pick the address explicitly. Open **Webchat hosting settings** (the gear) to see the active URL or change the address and restart Webchat. Use that URL on the other device. The administration page stays on localhost. If the URL works only on the host, check that the host firewall allows inbound TCP to the Webchat port from your LAN. The Windows peer firewall repair covers Tailscale only.

Choose **New thread** in the sidebar to start a chat, image, audio, transcription, decision or embedding session. On a phone, the threads button is in the composer. Use **API key** in the sidebar to save an inference key with the scopes you need. Choose the model beside the prompt. The list comes from the live network. The effort selector appears when the chosen chat model advertises reasoning levels. A pooled model offers the levels common to its chat deployments.

Specialized controls open when you start a thread. Use the sliders beside the model to reopen them. Image controls include size, batch count, steps, guidance, seed and negative prompt. The provider validates the combination. Decision threads can submit multiple questions together. Hover over a response's measurements to see what they include. Hover over the small graph in the sidebar for network activity.

The browser stores threads, submitted settings and ordinary input files for that origin. Switching browser profile, address, protocol or port can open a separate library. Download standalone images and audio during the visit. After a reload, use the circular arrow below a response to restore its prompt, model, settings and ordinary attachments. Each saved thread has a sidebar menu for renaming or deleting it.

### Chat tools and files

Choose a chat model that supports function calls. Open **Tools** under the prompt to enable **Workspace**, **Images** or **Speech**. Available switches depend on the selected chat model, current model catalog and key scopes. The browser remembers preferences for this site across sign-ins. All switches start off. With no active switches a message makes one chat request. The model, switches and effort at send time stay fixed until that turn ends.

**Workspace** enables a small document assistant. Try attaching a CSV and asking for a Word report with a table, or attach a standard fillable PDF and describe which fields to complete. The assistant can read text, DOCX and PDF text, use compatible media input, create folders, write and check files, compose illustrated DOCX and PDF reports, fill supported PDF forms and return a ZIP. It cannot execute programs, browse websites, submit forms or read arbitrary files on the computer. Scanned, encrypted and XFA documents may be unreadable. Review generated files before using them.

Generated pictures and speech appear as downloads automatically. With Workspace on, they are also saved in its 20 MiB allowance, together with submitted files, new files, folders and archives. Without Workspace, download media before leaving the page. The model gets a file reference to generated media and must request a read to see or hear it. Workspace tools operate locally in the open tab. Text and media the model reads still travel through Mango under its ordinary inference and logging policy.

Expand the activity row under a message to see its actions, then select an action to inspect the call, result or correction. Press **Stop** to cancel. Closing the tab interrupts the run. Completed writes may remain. The footer counts reported input and output across the turn. Hover for details. A partial count or missing usage means a provider omitted data. Older context is condensed locally as the conversation fills, preserving the saved conversation in the browser.

Under **Webchat settings** the default correction allowance is two attempts, with five rounds for media alone and sixty for Workspace. A round is one chat-model response. Tool calls can generate additional inference requests, subject to the same key limits as direct requests. A short task can finish in a single round.

**Keep one workspace** is on by default. Before replacing files in the same browser library, Webchat offers a ZIP export and asks for confirmation. Conversations remain available, expired downloads are marked, and returning to a reset workspace tells the model that the old files are gone. Turn off this setting to keep separate workspaces until browser storage runs out. Site storage can be evicted. Download important results while available.

**Fork conversation** copies a chat up to the chosen reply. Editing your message creates a separate branch and sends the revised input. Branches start without access to the original workspace. Editing a reply changes it in place and shows an edit timestamp to you. The next model receives the revised reply. Changing the model during a run takes effect on your next message.

**Public website · Reverse proxy** serves the locked workspace through a [dedicated HTTPS site](admin-cli.md#public-website-behind-an-https-proxy). Enter an existing Mango inference key. The site validates it before opening the local conversation library, which is separate for each key and site. **Remember this device** saves the key in this browser. Clear it on a shared computer. **Sign out** forgets the key and leaves saved threads on this device. Clear site data to erase them. Anyone with access to the browser profile or scripts on this origin may be able to read stored data.

Hosted and direct clients use the same scopes, priorities, key revocation, scheduling and logging. Hosted mode excludes the network activity display and administrative routes. Each website listener defaults to 60 inference POSTs per key per fixed minute and four simultaneous POSTs per key across its domains. The limits reset on listener restart. They do not cap tokens or apply to traffic entering other listeners. A revoked key is denied once revocation reaches the node. A disconnected node can still accept previously known keys.

## Connect a local model server

Choose a computer in **Serving** to see models from all its providers. Each row shows the provider name and address alongside a colored border. Search by model name, alias, provider, or address. **Manage provider** selects the connection for settings, refresh, and bulk serving controls. These controls affect only that provider.

Mango shares changes when the provider reports them. For providers without change notifications, the hourly scan picks up external changes. Use **Refresh catalog** on the owning computer for an immediate check. The clock icon beside **Model inventory** opens **Model history** when named models are missing. It shows saved model names, aliases and ratings. The same deployment automatically regains its settings when it returns. Entries with only internal IDs are omitted.

Click or focus **Alias** to see aliases from across the network that have the same input and output modalities as this model. Type to narrow the list, use the arrow keys and Enter to choose a suggestion, or type a new alias. Escape closes the list. When a model's modalities are unknown, you can still enter its alias manually.

Open **Serving**, choose **Add provider**, select the profile for an existing LM Studio, Unsloth Studio, Unsloth run, or llama.cpp server, enter its address and bearer token, then choose **Connect provider**. Existing provider fields are immediately editable and update automatically. A blank token preserves the stored credential; enter a replacement or use **Clear saved token** explicitly. Choose **Generic endpoint** for a server that implements the generic provider contract and enter its origin explicitly. The other profiles use their loopback defaults when the address is blank. HTTP is available on loopback. An explicitly configured non-loopback provider uses HTTPS. Mango protects saved provider tokens with Windows DPAPI for the current user. [Generic provider guide and runnable fixture](generic-provider.md)

**Attached** mode lets Mango inspect the provider and send inference requests. **Managed** mode authorizes the provider's supported model load and unload operations. To let Mango launch and stop a single-model llama-server, give it the full paths to the existing `llama-server.exe` and local GGUF file. An already running process stays under its original owner. The llama.cpp embeddings profile is for a single server started in embedding mode.

Load the model in its provider or use the authorized **Load** action. Use **Refresh catalog** to observe external changes. Each model card shows its provider ID, optional alias, capability ratings, and relevant fallback limits. **Use locally** gives that deployment preference when otherwise comparable placements are available. To clear the preference, choose **Automatic placement** under **Local model preference** in Serving. `GET /v1/models` lists eligible provider IDs and any user-set aliases within the caller's scope. Deployments under one embedding alias need a common vector space. Use a deployment-specific alias or configure an owner-declared compatible family.

Give compatible deployments the same alias to serve requests on either host. Chat deployments under one alias can have different context and input capabilities. Mango uses each request's inputs and estimated context when selecting a host, checks for current work, and prefers a placement that can run without displacing another resident model. A request that needs the larger context or image input can wait on the host that supports it. The shared alias lists the largest observed context available to the caller.

An exact provider model name has one set of capability ratings across the enrolled network. A matching deployment automatically uses those ratings. Edit an alias's own ratings in Serving under **Alias ratings**. An alias rating applies to the alias and leaves the exact models' ratings intact.

## Browser inference

Websites and browser extensions can use any inference operation available on the selected listener. Supply an inference key in the `Authorization: Bearer <key>` header on each request. For example, a translator that sends images in chat needs **Chat** and **Image input**. Give each trusted client its own key with the scopes it needs. Keep the key out of published client code.

Mango accepts cross-origin requests without cookies. Use the default Fetch credentials mode or `credentials: "omit"`. A browser can send an `OPTIONS` preflight without a key. The actual request still requires authorization. A rejected key returns HTTP 401 and insufficient scope returns HTTP 403. Read `error.message` in the JSON response for details. The dashboard session remains local and browser inference access grants no administrative rights.

## Network activity and capacity

Open **Activity** for time-based charts of network demand, available serving slots, and reported prompt and output token throughput. **Composite** aligns the fleet charts and contributor comparisons on one timeline. **Split** shows the contributor histories in individual tiles. Inspect a node for its resource readings, loaded models, and request paths. Each GPU's VRAM is plotted separately. Token rates use the usage reported when requests complete. The charts begin sampling when Activity opens and show gaps across missing observations. **Requests** contains the request list and retained history. Set the Activity refresh interval and first-class rating threshold in Settings. Mango queries the network while Activity is visible or when a client requests these statistics.

In **Activity → Request paths**, each request shows the authorizing key's display name. The same name keeps its color across updates, nodes and both layouts until you reload the page. A gray **Key unavailable** label means the serving node reported no name. For token totals by key, see **Requests → Usage and coverage**.

Use these Mango endpoints on the local listener or an enrolled node's Tailscale listener. Authenticate with a Mango inference key. The local dashboard can also use its existing session.

| Request | Result |
| --- | --- |
| `GET /v1/network/capacity` | Observed nodes, their ten-minute client counts and served models, per-GPU VRAM, and totals for first-class and open first-class nodes. Pass `minimumRating=5` to require a score of five for one query. |
| `GET /v1/network/capabilities?modality=text` | Rated exact model names and aliases that serve the specified modality. The key needs the matching inference scope. Use `model=NAME` to look up one exact name or alias. Supported modalities are `text`, `image`, `audio`, `embeddings`, and `systemOne`. |

A first-class node is a contributor that can currently serve a text or image model or alias meeting the rating threshold, which defaults to four. It is open after five minutes without a completed request and while it has no running request. The capacity response shows the last three served names on every first-class node and prefers aliases. If retained serving history is unavailable, it shows up to three of that node's highest-rated available models. A modality-specific rating takes precedence when present. Otherwise Mango uses the highest applicable task rating for a model that supports the modality. Unrated entries stay out of the capabilities response.

Each node counts distinct clients using its observed request source and key. Counts include current serving work. VRAM headroom is per discrete GPU and accounts for configured reserves and outstanding reservations. Missing telemetry appears as unknown. The `missing` list identifies peers that did not answer, including peers on older Mango versions. VRAM headroom and serving slots describe observed capacity. Mango still applies its ordinary provider and scheduling checks when loading a specific model.

Use the loopback host URL and current session bearer for the local API. The command `--url` returns the bearer as the `session` fragment. Keep it private. This PowerShell request invokes a chat alias.

```powershell
$session = [uri](dotnet .\src\Mango\bin\Release\net10.0-windows\Mango.dll --url)
$base = $session.GetLeftPart([System.UriPartial]::Authority)
$headers = @{ Authorization = 'Bearer ' + $session.Fragment.Substring(9) }
$body = @{
    model = '<your-model-alias>'
    messages = @(@{ role = 'user'; content = 'Say hello.' })
    max_tokens = 64
} | ConvertTo-Json -Depth 5
Invoke-RestMethod "$base/v1/chat/completions" -Method Post -Headers $headers -ContentType 'application/json' -Body $body
```

For the already-loaded workflow, disable just-in-time model loading in LM Studio and automatic switching and downloading in Unsloth. Start `unsloth run` with `--disable-tools`. Mango accepts client-executed function tools on deployments that report support and disables Unsloth host-side tool execution in forwarded requests.

The inference surface includes chat completions, embeddings, images, audio transcription, speech, and System One decisions when the provider supports the protocol. Image generation returns inline base64 and transcription accepts multipart audio. The provider decides what it can execute. Mango schedules around provider slots, benchmarks, and queue priority. See the [provider qualification results](plan/02-provider-integration.md) for historically tested combinations.

### Serve a prepared Strata model

Prepare a model in Strata Desktop or Terminal first. In **Serving → Add provider**, choose **Strata** and connect. Mango looks for Strata Control in standard Windows install locations. For a portable or custom installation, enter the local Strata installation folder. If Strata keeps its run configurations elsewhere, enter the folder that contains the `strata-*.json` files. **Refresh catalog** picks up changes made in Strata.

Choose a prepared text chat model. Use **Served context** to configure a smaller native context on the managed runtime where needed. Mango preserves the prepared model and starts a private loopback runtime. It schedules one Strata request at a time. A sole-model load goes to Strata for its capacity decision.

A managed Strata runtime can occupy an exclusive provider slot, so another request may need to reroute or wait. Close separate conflicting Strata instances through their owning program. **Stop and release computer** also cancels a managed load in progress. Mango follows the [residency policy](requirements/03-resources-and-scheduling.md#model-residency-and-memory-fit) when a request requires a model switch.

### Serve a prepared Basalt model

On Windows, choose **Basalt** in **Serving → Add provider**. Enter the full path to `basalt.exe` and a Basalt JSON configuration with one model and an explicit `alias`. The program directory must be able to find Basalt's CUDA and optional media dependencies. Mango starts its own loopback process with a private per-run credential. If the configured port is unavailable, Mango uses another private loopback port for that run. The provider registration and model IDs stay the same.

For a request that changes between Basalt and Strata, Mango releases the idle engine before loading the requested engine. If activity protection withdraws serving, Mango terminates either owned runtime immediately and then verifies that it exited. Image chat sends the image parts to the serving model for decoding and context accounting.

### Enable local inference

1. Turn on **Contribute this computer** in **Serving**. The machine can still accept and route requests as an ingress while it is a leech.
2. Models are enabled by default except identified LM Link models, which you can enable on their cards. Use **Serve all models**, **Serve no models**, or **Disable serving** to set what Mango routes.
3. Load the model in its provider for an attached endpoint. Mango can load a managed deployment on demand when the provider exposes that operation. The hosting program accepts or refuses the load and subsequent inference.

Use the benchmark controls for native timing and memory measurements. **Never** skips automatic runs. **Run now** schedules measurement. **When convenient** runs after five locally idle minutes, yields to client work, and defers measurements that would switch the resident resource mode. Running and settling benchmarks can occupy the provider. Missing or failed measurements remain visible without blocking ordinary serving.

Use measured RAM and per-device VRAM requirements or local overrides to configure checked co-residency. The check applies before an additional non-YOLO load. If the request needs a swap, Mango tries an eligible alternate first. Otherwise it waits for conflicting requests to finish, verifies the necessary unloads, then loads and serves the requested model. See [YOLO](yolo.md) for group eviction and on-demand loading.

Sustained external CPU or GPU activity makes the node yield local serving, including YOLO. Mango's own inference and benchmarks are excluded from the trigger. The node remains an ingress and resumes serving after the configured quiet cooldown, including when Mango reports a release-verification error. Restarting Mango starts with the saved contribution role and fresh provider observations. Missing attribution and memory pressure are diagnostic observations.

When Mango can confirm the loopback LM Studio server with the installed `lms` CLI, Serving shows separate cards for local and LM Link copies of the same model key. For a managed local copy with one exact indexed file, Mango lets LM Studio assign the instance name and verifies the device and file. When a linked copy uses the same name, Mango can serve the verified local copy if LM Studio reports matching instance settings. Use LM Studio's device selector to unload a shared name. Client-facing names come from the provider or an owner alias. LM Link execution belongs to the linked host.

## Set up a private Mango network

Install and sign in to Tailscale separately. Mango binds its peer and keyed inference listener to the Windows Tailscale adapter. The default peer port is `53781`. The browser settings and administrative API use the separate loopback listener.

Open **Network → Setup** in the local UI. On the first node, choose **Create network**, choose the local role and benchmark policy, and save the recovery record outside the network. On another node, choose **Find peers**, confirm the expected network ID, and join with the master password. A known Tailscale IP and optional port also work for manual enrollment. Create and Join reuse the password just entered to establish an ordinary ten-minute administration session, then open this computer in **Serving**. No second password entry is needed. If enrollment succeeds but unlock fails, the UI says so and offers the sidebar Unlock control without repeating enrollment. Mango reuses the enrolled node credential on subsequent launches; browser administration starts locked on a new page load. Use **Refresh network** to check the listener, reconcile state, or diagnose a failed connection.

The node view shows the last observed reachability, provider and model state, applied limits, and benchmark coverage. Unlock network administration to request a provider registration or edit an existing model or provider on any enrolled node. A saved request remains pending until the owning node reports applying it. For address changes that need new credentials or lifecycle permission, open **Serving** on the owning computer. The requested address and applied connection remain distinct; **Approve requested connection** grants the required local approval. Pending new connections also appear in the provider selector. Contribution, thresholds, reserves, benchmark policy, credentials, and process permissions are set on the owning machine.

Unlock network administration to change shared aliases and ratings or issue and revoke inference keys. Copy each newly issued key when it appears; closing its dialog clears it from the page. It can access the permitted `/v1` routes over Tailscale or on the local loopback address using `Authorization: Bearer <key>`. Requests can enter any enrolled node and use an eligible contributor. A known key can work from cached authority while that node is isolated. Issuing or revoking keys in an enrolled multi-node network requires another reachable member.

The serving node queues work when capacity is busy. Network administrators can change the five-minute maximum wait under **Private network → Inference queue**. The wait budget carries across retries. Mango returns HTTP 503 for unavailable capacity and 504 when the wait expires. Disconnecting cancels the request. Mango can retry a confirmed failure before output begins while the client is still connected.

For an agent using `POST /v1/chat/completions`, give each independent exchange a distinct `session_id` and reuse it for follow-ups through the same Mango ingress. Include the message history the model needs on each call. The ID controls routing only.

```json
{
  "model": "your-model-alias",
  "session_id": "research-run-42",
  "messages": [{"role": "user", "content": "Summarize the results."}]
}
```

Mango checks the top-level `session_id` first, then the `X-Session-ID` header, then the existing `Mango-Session` header. These forms share the same routing identity. Use a non-secret string of up to 256 characters. Null or blank values are treated as absent. Mango removes the top-level field before forwarding the request to peers or providers. Verbose and Everything logging can retain the original request body.

The ingress remembers the last successful worker for five minutes after each completion, scoped to the authenticated key and requested model or alias. The preference depends on the same eligible model instance remaining loaded. When another worker can start immediately, Mango can wait up to five seconds for the preferred slot within the original deadline.

Without a session ID, Mango can recognize a new user or tool turn that extends a previous chat history, including inline images. Repeating the same input alone counts as a fresh request. Concurrent branches of one history can run on separate workers and keep their own cache preferences as they grow.

To rotate the master password, unlock administration and use **Change master password** in **Network → Recovery**. Existing nodes, inference keys, and the recovery record stay valid. Mango checks enrolled computers first and asks for confirmation if any are unreachable. Those nodes receive the new password verifier when they reconnect. Use **Recover a forgotten password** if you need to regain access with the recovery record. **Full network reset** removes keys and private request state and requires peers to reenroll. It preserves reusable model settings and benchmarks. A recovery record cannot reconstruct missing data.

**Live requests** shows ingress placement and retries, plus this host's loading, queue, and execution state. The open page subscribes to local changes. The view keeps a bounded recent history in memory.

## Optional public HTTPS inference

Public inference starts off. To enable it, open **Public HTTPS inference**, enable the local upstream, and choose a port. The default upstream is `http://127.0.0.1:53782`. Point an existing HTTPS reverse proxy at that upstream. Enable streaming and request bodies up to 64 MiB, and give the upstream time to cover the configured queue wait and model preparation. Forward the inference `Authorization` header. Only the dedicated upstream should be proxied.

For example, this location block can go inside an existing HTTPS server in NGINX. Use the port configured in Mango. `proxy_set_header` replaces the client-provided forwarding header. [NGINX HTTP proxy module](https://nginx.org/en/docs/http/ngx_http_proxy_module.html)

```nginx
location / {
    proxy_pass http://127.0.0.1:53782;
    proxy_http_version 1.1;
    proxy_set_header X-Forwarded-For $remote_addr;
    client_max_body_size 64m;
    proxy_request_buffering off;
    proxy_buffering off;
    proxy_read_timeout 360s;
}
```

Set **Trusted proxy IPv4 address** to the proxy's loopback source IP only if the proxy overwrites `X-Forwarded-For` with the observed client address. Leave the field blank when attribution is unavailable. Mango reports the proxy address as the observed source in that case.

On a tailnet already configured for Funnel, the owner can run `tailscale funnel 53782` in the foreground and use the reported HTTPS origin. Stop the foreground command to withdraw that exposure. Leave the trusted proxy field blank for this setup. [Tailscale Funnel prerequisites and limits](https://tailscale.com/docs/features/tailscale-funnel)

Use **Check HTTPS from this node** after entering the origin. It checks that the HTTPS endpoint reaches this upstream using the host's normal certificate trust. To verify internet reachability, test the endpoint from outside the tailnet. Public requests use `Authorization: Bearer <inference-key>` with the key's configured scope and priority.

The public upstream serves these methods and paths.

- `GET /v1/models`
- `POST /v1/chat/completions`
- `POST /v1/embeddings`
- `POST /v1/images/generations`
- `POST /v1/audio/transcriptions`
- `POST /v1/audio/speech`
- `POST /v1/systemone`

## Logs and retention

Under **Requests → Usage and coverage**, select **From** and **Through** and choose **Calculate totals** for an inclusive range of up to 365 days. This reads existing retained client requests on demand, including collected records. Use the network collector for the best coverage. The report groups by key ID, excludes serving attempts, and flags partial days and missing token measurements. These are observed totals, subject to logging and retention settings. No separate token history is kept.

Open **Logs and retention** to view the available history for a day, filter by key name or source address, and see original requests separately from serving attempts. **Collect from network** refreshes coverage and retrieves new records. The lowest reachable enrolled node collects at the end of the day in the shared IANA timezone. The view remains available with partial results while collection runs or a peer is offline.

Open **System → Logging policy** and unlock network administration to edit the shared policy. Preferences update automatically. Sparse is the default and keeps metadata. Off stops recording new inference requests. Verbose also retains validated request bodies, and Everything also retains delivered response bodies. The chosen mode applies when the request starts. The independent **Retain operational events** setting covers events such as resource withdrawal and provider lifecycle failures. The default limits are seven days of raw records, thirty days of aggregate metadata, and 1 GiB of log storage per node. The oldest eligible files are evicted first when the cap shortens retention.

New networks use the first host's IANA timezone. Existing networks with no saved logging policy use UTC until a network administrator sets the timezone.

Expand a request in **Requests** to see which deployments Mango considered, why it skipped them, and how the request finished or moved. Sparse logs include this routing history without storing prompt or response content. The history is also available in the CLI and log export.

**Download day** exports a ZIP with `records.ndjson`, retained body files, and a coverage manifest. Check the manifest for unavailable peers, expired or incomplete bodies, and storage limits. Transport credentials and known credential-bearing fields are excluded. Model content can still contain private information. Coverage can improve on a later collection when peers return. If a collector is lost, its aggregate may be recoverable from original records still within retention.

**Clear logs** advances a network deletion generation. Reachable nodes clear their Mango-managed records and payloads, and offline nodes remain pending until they apply the deletion on reconnect or are removed. A full network reset also clears logs. Password recovery preserves them. Exported ZIP files are outside Mango's managed storage.


## Serving readiness and measurements

**Serving** brings together provider connection, model configuration, local lifecycle actions, contribution, YOLO, and measurements. Remote readiness shows its observation time. Provider credentials, lifecycle permissions, and co-residency choices are controlled on the owning machine. Local deployments appear before LM Link models.

Readiness reflects contribution and cooldown, provider reachability and compatibility, actual slots, benchmark or lifecycle activity, and any applicable additional-load check. A model with authorized on-demand loading can be a candidate while unloaded.

Local RAM/VRAM margins apply to checked additional loads. Blank margins restore defaults and a below-default margin needs a one-time local acknowledgement. Use comparable measurements or enter an explicit owner override. Recheck evidence after changing provider or device configuration. **Serving → Aliases** shows the deployments affected by a capability edit.

**Requests** pins running and queued requests above scrolling history. Each row shows a state glyph, total time, first-token latency, input and output tokens, generation rate, and prompt-cache reuse. Expand a row for its state, route and timing details. History supports day, key and source filters, collection coverage, and export. Logging policy lives in **System**; retained-data clearing lives in **System → Data**. **Network** separates computers, queue, inference keys, public access, recovery, and setup. Creating a key does not enable public access. Recovery and full reset remain separate named operations.
