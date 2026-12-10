using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Mango.Host;

namespace Mango.Providers;

internal sealed class BasaltAdapter(HttpClient http, ProviderEndpoint endpoint, Action changed)
    : ProviderAdapter(http, endpoint)
{
    private readonly object processGate = new();
    private WindowsJob? job;
    private Process? starter;
    private string? bearer;
    private string? generation;
    private volatile int allocationFailed;

    private sealed record Setup(string Model, string Pack, int Context, bool Vision);
    protected override string? Bearer => bearer;
    public override bool ValidatesChatContext => true;

    internal int[] ProcessIds()
    {
        lock (processGate) return job?.Processes() ?? [];
    }

    public override int? OwnedProcessId => ProcessIds().FirstOrDefault() is > 0 and var pid ? pid : null;

    private Setup ReadSetup()
    {
        if (!File.Exists(Endpoint.Executable) || Endpoint.ModelFile is not { } config)
            throw new ProviderFailure(409, "The authorized Basalt executable or configuration is missing.");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(config));
            var root = document.RootElement;
            var models = root.Get("models").Items().ToArray();
            if (models.Length != 1 || models[0].Text("alias") is not { } alias ||
                !ProviderIdentity.PublicIdentifier(alias) || models[0].Text("model") is not { } file)
                throw new ProviderFailure(400, "Use one Basalt model and give it an explicit alias in the configuration.");
            var pack = Path.GetFullPath(file, Path.GetDirectoryName(config)!);
            if (!Path.GetExtension(pack).Equals(".basalt", StringComparison.OrdinalIgnoreCase) || !File.Exists(pack))
                throw new ProviderFailure(409, "The registered Basalt pack is missing or has an invalid extension.");
            var engine = root.Get("engine");
            var context = models[0].Number("max-context") ?? engine.Number("max-context") ?? 8192;
            var vision = (models[0].Text("vision") ?? engine.Text("vision")) is { } mode && mode != "off";
            return new(alias, pack, context, vision);
        }
        catch (Exception error) when (error is IOException or JsonException or ArgumentException or UnauthorizedAccessException)
        {
            throw new ProviderFailure(400, "Mango could not read the registered Basalt configuration.");
        }
    }

    public override async Task<ProviderInventory> InspectAsync(CancellationToken cancellation)
    {
        var setup = ReadSetup();
        var pid = OwnedProcessId;
        ProviderInstance[] instances = [];
        var vision = setup.Vision;
        if (pid.HasValue)
        {
            var health = await JsonAsync("/health", cancellation);
            if (health.IsTrue("loaded") && health.Text("service") == "basalt" && health.Text("model") == setup.Model &&
                health.Number("max_context") is { } context)
            {
                var busy = await CheckBusyAsync(cancellation);
                instances = [new(setup.Model, context, 1, ProviderIdentity.Hash(setup.Pack, generation), busy, generation)];
                vision = health.IsTrue("images");
            }
        }
        var model = Model(setup.Model, setup.Model, null, vision ? ["text", "image"] : ["text"], ["text"],
            [InferenceOperation.Chat], instances, setup.Context, tools: true, structured: true,
            artifactBytes: new FileInfo(setup.Pack).Length, format: "Basalt") with { PreparedContext = setup.Context, LocalLoadPath = setup.Pack };
        return new(null, [model], true, true, pid.HasValue, pid, 1, LoadsSettled: true);
    }

    private async Task<bool> CheckBusyAsync(CancellationToken cancellation)
    {
        var state = await JsonAsync("/status", cancellation);
        return state.IsTrue("busy") || state.Number("queued") > 0;
    }

    public override async Task<bool?> CheckIdleAsync(ProviderModel model, CancellationToken cancellation) =>
        !OwnedProcessId.HasValue || !await CheckBusyAsync(cancellation);

    public override async Task LoadAsync(ProviderModel model, int? context, CancellationToken cancellation)
    {
        var setup = ReadSetup();
        if (setup.Model != model.NativeId)
            throw new ProviderFailure(409, "The Basalt model alias changed. Refresh the provider inventory.");
        if (OwnedProcessId.HasValue && (await InspectAsync(cancellation)).Models[0].Instances.Length != 0)
            return;
        await StopAsync(cancellation);
        var address = new Uri(Endpoint.Address);
        using (var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, address.Port) { ExclusiveAddressUse = true })
        {
            try { probe.Start(); }
            catch (System.Net.Sockets.SocketException) { throw new ProviderFailure(409, "The private Basalt port is already in use."); }
        }
        var keyFile = Path.GetTempFileName();
        try
        {
            bearer = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await File.WriteAllTextAsync(keyFile, bearer, cancellation);
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                WorkingDirectory = Path.GetDirectoryName(Endpoint.Executable!)!, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true
            };
            if (Path.GetFileName(start.FileName).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(WindowsJob).Assembly.Location);
            foreach (var argument in new[] { WindowsJob.StarterArgument, Endpoint.Executable!, "serve", "--config", Endpoint.ModelFile!,
                "--host", "127.0.0.1", "--port", address.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--api-key-file", keyFile, "--max-context", Math.Min(context ?? setup.Context, setup.Context).ToString(System.Globalization.CultureInfo.InvariantCulture) })
                start.ArgumentList.Add(argument);
            start.Environment.TryGetValue("PATH", out var path);
            start.Environment["PATH"] = start.WorkingDirectory + Path.PathSeparator + path;
            lock (processGate)
            {
                cancellation.ThrowIfCancellationRequested();
                allocationFailed = 0;
                job = new WindowsJob();
                starter = Process.Start(start) ?? throw new ProviderFailure(502, "Mango could not start Basalt.");
                job.Add(starter);
                starter.ErrorDataReceived += (_, line) =>
                {
                    if (line.Data is { } message && IsAllocationFailure(message))
                        allocationFailed = 1;
                };
                starter.OutputDataReceived += (_, _) => { };
                starter.BeginErrorReadLine();
                starter.BeginOutputReadLine();
                generation = Guid.NewGuid().ToString("N");
                starter.StandardInput.BaseStream.WriteByte((byte)'1');
                starter.StandardInput.Close();
            }
            changed();
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            ready.CancelAfter(ProviderLimits.LifecycleTimeout);
            while (OwnedProcessId.HasValue)
            {
                try
                {
                    if ((await InspectAsync(ready.Token)).Models[0].Instances.Length != 0)
                        return;
                }
                catch (ProviderFailure error) when (error.ConnectionRefused || error.Message == TemporarilyUnavailable) { }
                await Task.Delay(200, ready.Token);
            }
            cancellation.ThrowIfCancellationRequested();
            throw new ProviderFailure(503, "Basalt exited before the configured model was ready.", allocationFailure: allocationFailed != 0);
        }
        catch
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await StopAsync(cleanup.Token);
            throw;
        }
        finally { File.Delete(keyFile); }
    }

    public override async Task UnloadAsync(ProviderModel model, CancellationToken cancellation)
    {
        if (!OwnedProcessId.HasValue)
            return;
        // Basalt allows 300 seconds for disk checkpoints, then two 20-second force waits.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(6));
        try
        {
            using var response = await SendAsync(System.Net.Http.HttpMethod.Post, "/v1/unload",
                System.Net.Http.Json.JsonContent.Create(new { model = model.NativeId }), deadline.Token);
            await RequireInferenceSuccessAsync(response, deadline.Token);
            using var document = JsonDocument.Parse(await ReadBoundedAsync(response.Content,
                ProviderLimits.MaxControlBytes, deadline.Token));
            var state = document.RootElement;
            // v1_status is merged over status; success alone does not establish release.
            if (state.Text("service") != "basalt" || state.Text("model") != model.NativeId ||
                state.Get("loaded").ValueKind != JsonValueKind.False ||
                state.Get("loading").ValueKind != JsonValueKind.False)
                throw new ProviderFailure(502, "Basalt did not confirm model unload; checkpoint preservation is unverified.");
            await StopAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await StopAsync(cleanup.Token);
            if (cancellation.IsCancellationRequested)
                throw;
            throw new ProviderFailure(504, "Basalt graceful unload timed out and was forced to stop; checkpoint preservation is unverified.");
        }
        catch (JsonException)
        {
            throw new ProviderFailure(502, "Basalt returned invalid unload data; checkpoint preservation is unverified.");
        }
        catch (ProviderFailure error)
        {
            throw new ProviderFailure(error.Status, "Basalt graceful unload failed; checkpoint preservation is unverified. " + error.Message);
        }
    }

    internal void Interrupt()
    {
        lock (processGate)
        {
            if (job?.Processes().Length > 0)
                job.Terminate();
        }
    }

    public override async Task StopAsync(CancellationToken cancellation)
    {
        Interrupt();
        while (OwnedProcessId.HasValue)
            await Task.Delay(50, cancellation);
        lock (processGate)
        {
            starter?.Dispose();
            starter = null;
            job?.Dispose();
            job = null;
            bearer = generation = null;
        }
        changed();
    }
}
