# Publish and roll out Mango

Use PowerShell 7, Git, and the .NET SDK pinned in `global.json`. Push the reviewed commit to `main` first. The script builds that commit, even when the checkout has local edits. Publishing needs a GitHub credential with write access to Mango (from Git Credential Manager, `GH_TOKEN`, or `GITHUB_TOKEN`).

```powershell
./scripts/release-windows.ps1             # v0.0.1, then v0.0.2, etc.
./scripts/release-windows.ps1 -BuildOnly  # build to dist without publishing
./scripts/release-windows.ps1 -Candidate  # build and sign locally; no GitHub release or tag
./scripts/release-windows.ps1 -WithLinux -Draft  # stage signed canary assets in a GitHub draft
./scripts/release-windows.ps1 -WithLinux  # also package and sign Linux x64 and arm64
./scripts/release-windows.ps1 -WithLinux -WithMacOS  # signed Windows, Linux, and macOS fleet release
./scripts/release-windows.ps1 -Bump Minor # explicit: e.g. v0.1.0
./scripts/release-windows.ps1 -Bump Major # explicit: e.g. v1.0.0
```

With `-Draft`, qualify the assets in `dist/v<version>` and install the signed canary. After qualification, publish that same draft from GitHub to distribute the tested bytes.

With `-Candidate`, the same packaging and publisher signature steps produce local test assets from HEAD in `dist/v<version>` without requiring a push. No release or tag is created. Coordinate the proposed version before publishing; retain the tested ZIP and signed metadata for the eventual release.

Use `-Cutoff` only when changing the backend communications protocol. Increase the `MangoProtocolWindow` in `src/Mango/Mango.csproj` by one in the release commit. The script checks the previous tag and requires the flag and the window change together. Version bumps and protocol cutoffs are independent; ordinary feature changes stay in the same window.

Run one release at a time. GitHub receives a draft, the Windows ZIP, and its SHA-256 file. The script publishes only after GitHub confirms the upload. If an upload fails, check the draft on GitHub before retrying. Use `-Dotnet <full path>` if the SDK isn't in `PATH` and `-Notes <text>` for release notes.

Starting with v0.0.2, the script also signs release metadata containing the version, protocol window, cutoff flag, platform and ZIP digest. The publisher key is protected for the Windows user that releases Mango and lives outside the checkout at `%LOCALAPPDATA%\Mango.Release\publisher-key.dpapi`. When Codex created the key in its Windows app cache, the script also checks `%LOCALAPPDATA%\Packages\OpenAI.Codex_2p2nqsd0c76g0\LocalCache\Local\Mango.Release\publisher-key.dpapi`. The public key ships with Mango. Keep a protected, recoverable backup of the publisher key. A different key requires a planned trust transition before existing installs can verify its releases.

## Update the fleet

1. Push the release commit to `main` and publish a signed stable release with a package for every platform in the fleet.
2. Open Mango on one enrolled computer using its authenticated local dashboard. Go to **System → Updates** and click **Update clients** once. The equivalent command from the owning OS account is `Mango admin updates share`.
3. Read the per-computer results. Reachable, eligible computers verify the release independently and queue their restarts in rolling order, including the initiating computer. Pinned, unreachable, and ineligible computers appear in the results. Verify completion in **Network → Computers** or query each production `/peer/info` listener for `Mango-Release`.

Keep **Pin this version** off on computers that should receive updates. It defaults to off. When an older peer reconnects, updated peers reoffer their signed release through the normal update protocol, including with daily polling disabled. An older Mango that forwards inference to a newer, compatible peer also checks for the advertised signed release after the response finishes. Mango stages the package, drains ongoing requests, and restarts itself. Check **System → Updates** for the current state, `update-attempts.log` in the data directory for recorded attempt failures, and `update-result.json` for the install or rollback outcome. A protocol cutoff requires a manual upgrade.

Use an extracted [Windows package](windows-install.md), the [Linux managed launcher](linux-install.md#managed-systemd-updates), or the [macOS managed launcher](macos-install.md#managed-updates). When first introducing the new rollout, older peers still apply their old daily-update and deferral preferences to incoming offers.
