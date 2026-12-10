using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Mango.Host;
using Mango.Peers;
using Mango.Providers;
using Mango.Resources;

internal static class BasaltMigrationChecks
{
    public static async Task RunAsync(string executable, string configuration, string strata, string image)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var cancellation = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("mango-basalt-live-").FullName;
        var settings = new SnapshotFile<LocalSettings>(Path.Combine(directory, "local-settings.json"), LocalSettings.Validate);
        await settings.LoadAsync(new LocalSettings { Role = LocalRole.Contributor });
        const long ram = 64L * 1024 * 1024 * 1024;
        using var resources = new ResourceProtection(directory, settings,
            (_, at) => new(at, ram, ram, 0, 0, [], "Migration fixture", [], true, null));
        await resources.InitializeAsync();
        await using var providers = new ProviderCatalog(directory, resources);
        await providers.InitializeAsync();
        var basaltPort = FreePort();
        var strataPort = FreePort();
        var basalt = await providers.ConfigureAsync(new(null, ProviderProfile.Basalt, ProviderMode.Managed,
            $"http://127.0.0.1:{basaltPort}", null, false, executable, configuration), cancellation);
        await providers.ConfigureAsync(new(null, ProviderProfile.Strata, ProviderMode.Managed,
            $"http://127.0.0.1:{strataPort}", null, false, null, null, StrataControl: strata), cancellation);
        await using var network = new PeerNetwork(directory, FreePort(), providers, settings,
            _ => Task.FromResult(TailnetStatus.Waiting));
        await network.InitializeAsync();
        await resources.InspectStartupAsync(providers, cancellation);
        var local = new LocalWeb();
        await using var app = local.Build(0, directory, settings, new LoginStartup(directory), providers, network);
        await app.StartAsync(cancellation);
        var workers = Task.WhenAll(network.RunAsync(app.Lifetime.ApplicationStopping), providers.RunAsync(app.Lifetime.ApplicationStopping),
            resources.RunAsync(providers, app.Lifetime.ApplicationStopping));
        using var client = new HttpClient { BaseAddress = new(app.Urls.Single()), Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            new Uri(local.BrowserUrl(client.BaseAddress.ToString())).Fragment["#session=".Length..]);
        try
        {
            var nova = "qwen4-35b-a3b";
            var flash = "qwen3.8-flash-next-iq2_xs";
            Check(providers.View.Models.Any(item => item.Model.NativeId == flash), "Flash Next discovery");
            Check(providers.View.Models.All(item => !item.Model.NativeId.Contains("ud-iq3_xxs", StringComparison.OrdinalIgnoreCase)), "retired Strata model absent");
            await Chat(nova, "Answer with the number 4 only. What is two plus two?", "4");
            Check(await Listening(basaltPort) && !await Listening(strataPort), "Mango started Basalt alone for the cold request");
            await providers.RefreshAsync(basalt.Id, cancellation);
            Check(providers.View.Models.Single(item => item.EndpointId == basalt.Id).Instance is { Busy: false },
                "Basalt reports idle with zero queued requests");
            await Chat(flash, "Answer with the number 4 only. What is two plus two?", "4");
            Check(await Listening(strataPort) && !await Listening(basaltPort), "Mango shut down Basalt before loading Flash Next");

            var large = "data:image/png;base64," + Convert.ToBase64String(await File.ReadAllBytesAsync(image, cancellation));
            object[] images = [new { type = "image_url", image_url = new { url = large } },
                new { type = "text", text = "What solid color is this image? Answer with just the color." }];
            Check(large.Length > ProviderLimits.MaxRequestBytes, "fixture exercises both old request and image upload caps");
            await Chat(nova, images, "blue");
            Check(await Listening(basaltPort) && !await Listening(strataPort), "Mango released Strata before serving a large Basalt image");
            await HardCut(nova, basaltPort);
            await HardCut(flash, strataPort);
        }
        finally
        {
            app.Lifetime.StopApplication();
            await workers;
            await app.StopAsync();
        }

        async Task HardCut(string model, int port)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
            {
                Content = JsonContent.Create(new { model, stream = true, max_tokens = 8192, reasoning_effort = "off", temperature = 0,
                    messages = new[] { new { role = "user", content = "Write a 6000-word story. Start immediately and use detailed dialogue." } } })
            };
            using var streaming = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            streaming.EnsureSuccessStatusCode();
            Check(streaming.Content.Headers.ContentType?.MediaType == "text/event-stream", $"Mango returned an event stream for {model}");
            using var reader = new StreamReader(await streaming.Content.ReadAsStreamAsync(cancellation));
            string? line;
            do { line = await reader.ReadLineAsync(cancellation); }
            while (line is not null && !(line.StartsWith("data:", StringComparison.Ordinal) && line.Contains("\"delta\"", StringComparison.Ordinal)));
            Check(line is not null, $"Mango received a streamed delta from {model}");
            Check(await Listening(port), $"The engine serving {model} is listening before activity release");
            var remaining = reader.ReadToEndAsync(cancellation);
            var release = await providers.ReleaseManagedAsync(cancellation, includeYolo: true);
            Check(release.Error is null && !await Listening(basaltPort) && !await Listening(strataPort),
                $"Activity release stopped the engine serving {model}");
            try
            {
                var tail = await remaining;
                Check(!tail.Contains("\"finish_reason\":\"length\"", StringComparison.Ordinal) &&
                    !tail.Contains("\"finish_reason\":\"stop\"", StringComparison.Ordinal), "Activity release cut the original generation");
            }
            catch (IOException) { Console.WriteLine("Activity release terminated the live stream."); }
        }

        async Task Chat(string model, object content, string expected)
        {
            using var response = await client.PostAsJsonAsync("/v1/chat/completions", new
            {
                model, max_tokens = 32, reasoning_effort = "off", temperature = 0,
                messages = new[] { new { role = "user", content } }
            }, cancellation);
            var body = await response.Content.ReadAsStringAsync(cancellation);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Mango returned {(int)response.StatusCode} for {model}: {body}");
            using var json = JsonDocument.Parse(body);
            var output = json.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            Check(output?.Contains(expected, StringComparison.OrdinalIgnoreCase) == true, $"Mango chat returned the expected answer for {model}");
        }
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private static async Task<bool> Listening(int port)
    {
        using var socket = new TcpClient();
        try { await socket.ConnectAsync(IPAddress.Loopback, port); return true; }
        catch (SocketException) { return false; }
    }

    private static void Check(bool condition, string step)
    {
        if (!condition) throw new InvalidOperationException(step);
        Console.WriteLine(step);
    }
}
