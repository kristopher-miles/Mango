# Managed Basalt swaps

Normal managed unload and scheduler displacement use `StopAsync`: immediately terminate Mango's owned Windows process job, wait for its processes to exit, dispose the job and clear ownership. The existing catalog lifecycle verification completes before loading a replacement. This restores the v0.0.46 behavior.

Mango sends no unload HTTP request and does not wait for checkpoint flushing, including when disk persistence was enabled in the Basalt configuration. It adds no disk KV writes or parking. RAM conversation reuse between agents sharing one loaded model is configured in Basalt outside Mango; Mango does not preserve it across runtime termination. Safety release, forced stop, serving, placement and cancellation behavior remain unchanged.

`dotnet run --project tests/Mango.Tests -c Release -- --basalt-swap-checks` exercises real Windows managed processes through `PreparePlacementAsync` and `ManageAsync`. Both fixture models have disk persistence configured and an unload HTTP endpoint that blocks indefinitely if called. The test verifies zero unload HTTP calls, prompt manual unload and replacement loading, old process exit and ownership cleanup before replacement startup, and safety release. Installed providers and model packs are not used.
