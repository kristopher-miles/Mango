using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Mango.Host;
using Mango.Peers;
using Mango.Providers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static partial class PeerChecks
{
    public static async Task CheckParallelStreamsAsync(string root)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var status = await Tailnet.ReadAsync(token);
        var address = status.LocalAddresses.FirstOrDefault() ??
            throw new InvalidOperationException("Parallel mesh qualification requires a local Tailscale interface.");
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, ResponseDrainTimeout = TimeSpan.Zero });
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, ResponseDrainTimeout = TimeSpan.Zero });

        const string primary = "parallel-primary";
        const string otherLane = "parallel-independent";
        const string replacement = "parallel-replacement";
        var gate = new object();
        var loaded = new Dictionary<string, string>();
        var active = new Dictionary<string, int>();
        var entered = new ConcurrentDictionary<int, TaskCompletionSource<string>>();
        var holds = new ConcurrentDictionary<int, TaskCompletionSource>();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primaryLoading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishPrimaryLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primaryLoads = 0;
        var primaryUnloads = 0;
        var rejected = 0;
        TaskCompletionSource<string> Arrival(int stream) => entered.GetOrAdd(stream,
            _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        TaskCompletionSource Hold(int stream) => holds.GetOrAdd(stream,
            _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        string Lane(string model) => model == otherLane ? "gpu-b" : "gpu-a";
        int Capacity(string model) => model == primary ? 8 : 1;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var fixture = builder.Build();
        fixture.MapGet("/api/v1/models", () =>
        {
            lock (gate)
                return Results.Json(new
                {
                    max_loaded_models = 2,
                    loads_settled = finishPrimaryLoad.Task.IsCompleted,
                    models = new[] { primary, otherLane, replacement }.Select(key => new
                    {
                        key, type = "llm", residency_lane = Lane(key), max_context_length = 4096,
                        loaded_instances = loaded.TryGetValue(key, out var id)
                            ? new[] { new { id, busy = active.GetValueOrDefault(key) != 0, active_requests = active.GetValueOrDefault(key),
                                config = new { context_length = 4096, parallel = key == primary ? 8 : (int?)null } } }
                            : []
                    }).ToArray()
                });
        });
        fixture.MapPost("/api/v1/models/load", async (JsonElement body, CancellationToken stop) =>
        {
            var key = body.Text("model")!;
            if (key == primary)
            {
                Interlocked.Increment(ref primaryLoads);
                primaryLoading.TrySetResult();
                await finishPrimaryLoad.Task.WaitAsync(stop);
            }
            lock (gate)
            {
                if (loaded.Keys.Any(model => Lane(model) == Lane(key))) return Results.Conflict();
                var id = Guid.NewGuid().ToString("N");
                loaded.Add(key, id);
                return Results.Json(new { instance_id = id, load_config = new { parallel = Capacity(key) } });
            }
        });
        fixture.MapPost("/api/v1/models/unload", (JsonElement body) =>
        {
            lock (gate)
            {
                var key = loaded.SingleOrDefault(pair => pair.Value == body.Text("instance_id")).Key;
                if (key is null) return Results.NotFound();
                if (active.GetValueOrDefault(key) > 0) return Results.Conflict();
                loaded.Remove(key);
                if (key == primary) primaryUnloads++;
                return Results.Ok();
            }
        });
        fixture.MapPost("/v1/chat/completions", async (HttpContext context, JsonElement body) =>
        {
            var instance = body.Text("model");
            var index = int.Parse(body.GetProperty("messages")[0].Text("content")!);
            string key;
            lock (gate)
            {
                key = loaded.SingleOrDefault(pair => pair.Value == instance).Key;
                if (key is null || active.GetValueOrDefault(key) >= Capacity(key))
                {
                    Interlocked.Increment(ref rejected);
                    context.Response.Headers["Mango-Inference-Admission"] = "rejected";
                    context.Response.StatusCode = 409;
                    return;
                }
                active[key] = active.GetValueOrDefault(key) + 1;
            }
            try
            {
                context.Response.ContentType = "text/event-stream";
                await context.Response.WriteAsync($"data: {{\"model\":\"{instance}\",\"choices\":[]}}\n\n", context.RequestAborted);
                Check(Arrival(index).TrySetResult(instance!), $"stream {index} has only one accepted provider execution");
                await Hold(index).Task.WaitAsync(context.RequestAborted);
                await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                if (index == 0) cancelled.TrySetResult();
            }
            finally
            {
                lock (gate) active[key]--;
            }
        });
        await fixture.StartAsync(token);

        await using var worker = await Host.StartAsync(Path.Combine(root, "parallel-worker"), status, Port(address), benchmarkFixtures: true);
        await using var ingress = await Host.StartAsync(Path.Combine(root, "parallel-ingress"), status, Port(address));
        var created = await Local(http, worker, "network/create", new { name = "Parallel worker", password = Password, benchmarkPolicy = BenchmarkPolicy.Never });
        await Local(http, ingress, "network/join", new JoinNetworkRequest("Parallel ingress", worker.TailAddress,
            created.GetProperty("identity").GetProperty("id").GetGuid(), Password, BenchmarkPolicy.Never, Role: LocalRole.Leech));
        var workerAdmin = await Unlock(http, worker, Password);
        var settings = (await Local(http, worker, "settings")).GetProperty("settings").Deserialize<LocalSettings>(Json)!;
        await Local(http, worker, "settings", new { settings = settings with { Role = LocalRole.Contributor } }, expected: 204);
        var endpoint = await Local(http, worker, "providers",
            new { profile = "generic", mode = "managed", address = fixture.Urls.Single() }, workerAdmin);
        var bearer = (await Issue(http, ingress, await Unlock(http, ingress, Password), "parallel-client")).GetProperty("secret").GetString();
        await Eventually(() => ingress.Network.Snapshot.Records.Catalogs.Any(catalog => catalog.Models.Any(model =>
            model.ProviderIdentifiers?.Contains(primary) == true && !model.Loaded && model.LocallyAvailable == true)), "remote cold provider is discoverable");

        async Task<HttpResponseMessage> Stream(int index, string model = primary)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, ingress.TailAddress + "/v1/chat/completions");
            request.Headers.Authorization = new("Bearer", bearer);
            request.Content = JsonContent.Create(new { model, stream = true,
                messages = new[] { new { role = "user", content = index.ToString() } } });
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        }
        int Waiting() => JsonSerializer.SerializeToElement(worker.Network.SchedulingView(), Json).GetProperty("waiting").GetInt32();
        async Task Finish(int index, HttpResponseMessage response, string model)
        {
            using (response)
            {
                Hold(index).TrySetResult();
                var body = await response.Content.ReadAsStringAsync(token);
                Check(response.IsSuccessStatusCode && body.Contains($"\"model\":\"{model}\"") && body.EndsWith("data: [DONE]\n\n"),
                    $"stream {index} returned its public model and SSE terminator");
            }
        }

        var streams = new[] { Stream(0) }.Concat(Enumerable.Range(1, 7).Select(index => Stream(index))).ToArray();
        await primaryLoading.Task.WaitAsync(token);
        await Eventually(() => Waiting() == 8, "eight requests from one key are admitted to the same cold queue");
        finishPrimaryLoad.TrySetResult();
        string[] instanceIds;
        try
        {
            instanceIds = await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Arrival(index).Task))
                .WaitAsync(TimeSpan.FromSeconds(12), token);
        }
        catch (TimeoutException error)
        {
            var replies = string.Join(", ", streams.Select((stream, index) =>
                $"{index}={stream.Status}/{(stream.IsCompletedSuccessfully ? (int)stream.Result.StatusCode : 0)}"));
            throw new InvalidOperationException($"Provider accepted {entered.Count(item => item.Value.Task.IsCompleted)} streams; " +
                $"rejected {rejected}; HTTP {replies}. Worker: {JsonSerializer.Serialize(worker.Network.SchedulingView(), Json)}", error);
        }
        var live = await Task.WhenAll(streams).WaitAsync(token);
        Check(instanceIds.Distinct().Count() == 1 && primaryLoads == 1, "eight overlapping streams share one cold-loaded instance");
        var ninth = Stream(8);
        await Eventually(() => Waiting() == 1, "ninth request queues at the provider slot limit");
        Check(!Arrival(8).Task.IsCompleted, "overflow has no provider execution while all slots are occupied");
        var independent = Stream(9, otherLane);
        await Arrival(9).Task.WaitAsync(token);
        var secondIndependent = Stream(11, otherLane);
        await Eventually(() => Waiting() == 2, "no advertised parallel count defaults to one slot");
        Check(!Arrival(11).Task.IsCompleted, "single-slot stream stays queued while the other lane is full");
        await Finish(9, await independent, otherLane);
        await Finish(11, await secondIndependent, otherLane);
        await Finish(7, live[7], primary);
        Check(await Arrival(8).Task.WaitAsync(token) == instanceIds[0], "queued request takes the released slot on the same instance");

        await Finish(6, live[6], primary);
        await Local(http, worker, "providers/refresh", new { id = endpoint.GetProperty("id").GetGuid() }, workerAdmin, expected: 204);
        var warm = Stream(12);
        Check(await Arrival(12).Task.WaitAsync(token) == instanceIds[0],
            "refreshed inventory with seven active requests still allows the eighth slot");

        var swap = Stream(10, replacement);
        await Eventually(() => Waiting() == 1, "same-lane switch queues behind active streams");
        live[0].Dispose();
        await cancelled.Task.WaitAsync(token);
        Check(primaryUnloads == 0, "client cancellation does not release the instance while sibling streams are active");
        await Task.WhenAll(Enumerable.Range(1, 5).Select(index => Finish(index, live[index], primary))
            .Append(Finish(8, await ninth, primary)).Append(Finish(12, await warm, primary)));
        await Arrival(10).Task.WaitAsync(token);
        await Finish(10, await swap, replacement);
        Check(primaryUnloads == 1 && rejected == 0, "same-lane replacement unloads only after streams have settled");
        Console.WriteLine("Parallel mesh checks passed: one client and key, eight overlapping SSE streams, one cold load, queued ninth, independent lane, cancellation, and exclusive swap.");
    }
}
