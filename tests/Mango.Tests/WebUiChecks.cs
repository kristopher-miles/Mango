using System.Text.Json;
using System.Net.Http.Json;
using Mango.Host;
using Mango.Peers;

internal static class WebUiChecks
{
    public static async Task RunAsync(string root)
    {
        var clock = new ProviderRecoveryChecks.MaintenanceClock();
        var directory = Directory.CreateDirectory(Path.Combine(root, "tab-test")).FullName;
        var tabs = new BrowserSessions(directory, clock);
        var token = await tabs.IssueAsync();
        clock.Advance(TimeSpan.FromHours(23));
        Check(await tabs.IssueAsync() == token, "an open dashboard refreshes its restart window");
        clock.Advance(TimeSpan.FromHours(2));
        var restarted = new BrowserSessions(directory, clock);
        Check(await restarted.AcceptsAsync(token) && !await restarted.AcceptsAsync(PeerCredentials.Secret()),
            "only the previously authenticated browser resumes");
        clock.Advance(TimeSpan.FromHours(22));
        Check(!await restarted.AcceptsAsync(token), "a dormant browser verifier expires");
        Check(await tabs.AcceptsAsync(token), "suspending a tab does not expire it on the original process");
        var store = new SnapshotFile<LocalSettings>(Path.Combine(root, "ui-preferences.json"), LocalSettings.Validate);
        await store.LoadAsync(new());
        var baseline = store.Value;
        LocalSettingsPatch Patch(string name, object? value, object? expected, bool consent = false) => new(
            new() { [name] = JsonSerializer.SerializeToElement(value, SnapshotFile<LocalSettings>.Json) },
            new() { [name] = JsonSerializer.SerializeToElement(expected, SnapshotFile<LocalSettings>.Json) }, consent);
        await Task.WhenAll(
            store.UpdateAsync(current => current with { Role = LocalRole.Contributor }),
            store.UpdateAsync(current => Patch("sampleSeconds", 4, baseline.SampleSeconds).Apply(current, 2048)));
        Check(store.Value is { Role: LocalRole.Contributor, SampleSeconds: 4 }, "disjoint tray and UI changes survive");
        Reject(409, () => Patch("sampleSeconds", 6, 2).Apply(store.Value, 2048));
        Reject(400, () => Patch("sampleSeconds", 1, 4).Apply(store.Value, 2048));
        Reject(400, () => Patch("sampleSeconds", "wrong", 4).Apply(store.Value, 2048));
        Reject(400, () => Patch("reducedReserveConsent", true, false).Apply(store.Value, 2048));
        Reject(400, () => Patch("ramReserveMiB", 0, null).Apply(store.Value, 2048));
        var consented = Patch("ramReserveMiB", 0, null, true).Apply(store.Value, 2048);
        Check(consented is { RamReserveMiB: 0, ReducedReserveConsent: true }, "explicit reserve acknowledgement is retained");
        var defaulted = Patch("ramReserveMiB", null, 0).Apply(consented, 2048);
        Check(defaulted.RamReserveMiB is null && defaulted.EffectiveRamReserveMiB(2048) == 2048, "blank restores default reserve");
        await store.UpdateAsync(current => Patch("dailyUpdates", true, false).Apply(current, 2048));
        Check(store.Value is { DailyUpdates: true, Role: LocalRole.Contributor, SampleSeconds: 4 }, "maintenance update keeps local protection");
        Console.WriteLine("WebUI preference validation and concurrent-writer checks passed.");
    }

    internal static async Task CheckChatHostAsync(HttpClient http, Uri console)
    {
        var settings = new Uri(console, "/api/local/webchat");
        using var status = await http.GetFromJsonAsync<JsonDocument>(settings);
        var interfaces = status!.RootElement.GetProperty("interfaces").Deserialize<WebChatAddress[]>(SnapshotFile<LocalSettings>.Json)!;
        Check(interfaces.All(item => !string.IsNullOrWhiteSpace(item.Adapter)) &&
            interfaces.Select(item => item.Address).Distinct().SequenceEqual(status.RootElement.GetProperty("addresses").Deserialize<string[]>()!),
            "Webchat identifies the adapter for each distinct address in CLI order");
        var off = WebChatSettings.Off;
        int port;
        using (var free = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            free.Start();
            port = ((System.Net.IPEndPoint)free.LocalEndpoint).Port;
        }
        var on = new WebChatSettings("localhost", port);
        var origin = new Uri(on.Origin()!);
        using var start = await http.PutAsJsonAsync(settings, new WebChatUpdate(on, off));
        start.EnsureSuccessStatusCode();
        using var page = await http.GetAsync(origin);
        Check((await page.Content.ReadAsStringAsync()).Contains("Mango · Webchat"), "dedicated Webchat listener serves the studio");
        using var api = await http.GetAsync(new Uri(origin, "/v1/models"));
        Check(api.StatusCode == System.Net.HttpStatusCode.Unauthorized, "Webchat requires an inference key even with a console token");
        await PeerChecks.BrowserRequest(http, new Uri(origin, "/v1/models").AbsoluteUri, expected: 401);
        await PeerChecks.BrowserRequest(http, new Uri(origin, "/v1/chat/completions").AbsoluteUri, preflight: "POST");
        await PeerChecks.BrowserRequest(http, origin.AbsoluteUri, expected: 403, cors: false);
        using var admin = await http.GetAsync(new Uri(origin, "/api/local/settings"));
        Check(admin.StatusCode == System.Net.HttpStatusCode.NotFound, "Webchat cannot serve administration");
        using var conflict = await http.PutAsJsonAsync(settings, new WebChatUpdate(off, off));
        Check(conflict.StatusCode == System.Net.HttpStatusCode.Conflict, "stale Webchat configuration rejected");
        using var invalid = await http.PutAsJsonAsync(settings, new WebChatUpdate(on with { Mode = "http", Address = "0.0.0.0" }, on));
        Check(invalid.StatusCode == System.Net.HttpStatusCode.BadRequest, "LAN exposure needs a specific interface");
        using var stop = await http.PutAsJsonAsync(settings, new WebChatUpdate(off, on));
        stop.EnsureSuccessStatusCode();
        Console.WriteLine("Webchat listener and authorization checks passed.");
    }

    private static void Reject(int status, Action work)
    {
        try { work(); }
        catch (PeerFailure error) when (error.Status == status) { return; }
        throw new InvalidOperationException($"Expected preference rejection {status}.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
