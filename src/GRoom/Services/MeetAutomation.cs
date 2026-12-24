using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GRoom.Config;
using GRoom.Infrastructure;

namespace GRoom.Services;

public sealed record JoinOptions(ScreenRole Role, string MeetUrl, bool Mic, bool Cam, string? CameraLabel, string Layout);
public sealed record MeetState(bool InCall, bool MicOn, bool CamOn, bool Ended, string? Title);

/// <summary>What the orchestrator needs from Meet; lets the state machine be tested without a browser.</summary>
public interface IMeetAutomation
{
    Task JoinAsync(JoinOptions o, CancellationToken ct);
    Task<MeetState> GetStateAsync(ScreenRole role, CancellationToken ct);
    Task SetMicAsync(ScreenRole role, bool on, CancellationToken ct);
    Task LeaveAsync(ScreenRole role, CancellationToken ct);
}

/// <summary>Drives Google Meet in a Chrome instance through CDP and an injected DOM agent.</summary>
public sealed partial class MeetAutomation(ChromeManager chrome, ConfigStore store, ILogger<MeetAutomation> log) : IMeetAutomation
{
    private static readonly string AssetDir = Path.Combine(AppContext.BaseDirectory, "Assets");
    private static readonly string[] RequiredSelectors = { "join", "leave", "micTurnOff", "micTurnOn", "camTurnOff", "camTurnOn" };

    [GeneratedRegex(@"^([a-z]{3})-?([a-z]{4})-?([a-z]{3})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MeetCode();
    [GeneratedRegex(@"^/lookup/[A-Za-z0-9_-]+\z")]
    private static partial Regex LookupPath();

    public string SelectorsPath => Path.Combine(store.DataDir, "meet-selectors.json");

    public string LoadSelectorsJson()
    {
        var node = JsonNode.Parse(ReadSelectors())!.AsObject();
        node.Remove("_info");
        return node.ToJsonString();
    }

    /// <summary>The admin's version if there is one, otherwise the shipped default.</summary>
    public string ReadSelectors() => File.ReadAllText(File.Exists(SelectorsPath) ? SelectorsPath : Path.Combine(AssetDir, "meet-selectors.json"));

    public void SaveSelectors(string json)
    {
        var tmp = SelectorsPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, SelectorsPath, overwrite: true);
    }

    /// <summary>Checks structure and regex syntax, so a typo cannot silently break joining. Returns an error or null.</summary>
    public static string? ValidateSelectors(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return "Selectors must be a JSON object";
            foreach (var key in RequiredSelectors)
                if (root[key] is not JsonArray { Count: > 0 }) return $"\"{key}\" must be a non-empty list";
            foreach (var (key, value) in root)
            {
                if (key == "_info") continue;
                var lists = key == "layouts" && value is JsonObject layouts ? layouts.Select(l => l.Value) : new[] { value };
                foreach (var list in lists)
                {
                    if (list is not JsonArray patterns) return $"\"{key}\" must be a list of patterns";
                    foreach (var p in patterns) _ = new Regex(p!.GetValue<string>(), RegexOptions.ECMAScript | RegexOptions.IgnoreCase);
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NullReferenceException) { return ex.Message; }
    }

    /// <summary>Accepts only real Meet links/codes, so the touch endpoint cannot be used to open arbitrary URLs.</summary>
    public static string? NormalizeMeetUrl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var s = input.Trim();
        if (MeetCode().Match(s) is { Success: true } m) return FromCode(m);
        if (s.StartsWith("meet.google.com/", StringComparison.OrdinalIgnoreCase)) s = "https://" + s;
        if (Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host == "meet.google.com" && u.IsDefaultPort && u.UserInfo == "")
        {
            if (MeetCode().Match(u.AbsolutePath.Trim('/')) is { Success: true } c) return FromCode(c);
            if (LookupPath().IsMatch(u.AbsolutePath)) return "https://meet.google.com" + u.AbsolutePath; // lookup ids are case-sensitive
        }
        return null;

        static string FromCode(Match m) => $"https://meet.google.com/{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value}".ToLowerInvariant();
    }

    /// <summary>The xxx-xxxx-xxx code of a Meet link, or null (lookup links have none).</summary>
    public static string? CodeOf(string? url) =>
        NormalizeMeetUrl(url) is { } n && MeetCode().IsMatch(n[(n.LastIndexOf('/') + 1)..]) && !n.Contains("/lookup/") ? n[(n.LastIndexOf('/') + 1)..] : null;

    public async Task JoinAsync(JoinOptions o, CancellationToken ct)
    {
        // A new CDP session drops the previous init script; the new one carries the right camera
        await chrome.ResetCdpAsync(o.Role);
        var cdp = await chrome.GetCdpAsync(o.Role, ct);
        var filter = File.ReadAllText(Path.Combine(AssetDir, "device-filter.js"))
            .Replace("__CAM__", JsonSerializer.Serialize(o.CameraLabel ?? ""))
            .Replace("__MIC__", JsonSerializer.Serialize(AudioService.MicLabel));
        await cdp.AddInitScriptAsync(filter, ct);

        var lang = store.Current.MeetLanguage;
        var url = o.MeetUrl + (o.MeetUrl.Contains('?') ? "&" : "?") + "hl=" + Uri.EscapeDataString(lang);
        log.LogInformation("[{Role}] Opening {Url}", o.Role, url);
        await cdp.NavigateAsync(url, ct);
        await Task.Delay(2500, ct);

        var sel = LoadSelectorsJson();
        var want = JsonSerializer.Serialize(new { mic = o.Mic, cam = o.Cam });
        var admissionDeadline = DateTime.UtcNow.AddSeconds(store.Current.Meet.AdmissionTimeoutSeconds);
        var loadDeadline = DateTime.UtcNow.AddSeconds(60);
        string last = "";

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var r = await AgentAsync(cdp, $"__mr.step({sel},{want})", ct);
            var s = r.ValueKind == JsonValueKind.Object ? r.GetProperty("s").GetString() ?? "" : "loading";
            if (s != last) { log.LogInformation("[{Role}] Meet state: {S}", o.Role, s); last = s; }

            switch (s)
            {
                case "in-call":
                    await AfterJoinAsync(cdp, sel, o, ct);
                    return;
                case "denied":
                    throw new InvalidOperationException("The request to join was denied");
                case "ended":
                    throw new InvalidOperationException("The meeting is not available or has ended");
                case "waiting":
                case "clicked-join":
                    loadDeadline = DateTime.MaxValue;
                    if (DateTime.UtcNow > admissionDeadline) throw new TimeoutException("Nobody let the room in");
                    break;
                default:
                    if (DateTime.UtcNow > loadDeadline)
                        throw new TimeoutException("Meet preview page not recognized. Is the room account signed in? Are the selectors up to date?");
                    break;
            }
            await Task.Delay(s is "loading" or "waiting" or "clicked-join" ? 1000 : 400, ct);
        }
    }

    private async Task AfterJoinAsync(CdpClient cdp, string sel, JoinOptions o, CancellationToken ct)
    {
        await Task.Delay(2000, ct);
        // Enforce the microphone state in the call (Meet partly remembers it per profile)
        var st = await GetStateAsync(o.Role, ct);
        if (st.MicOn != o.Mic) await AgentAsync(cdp, $"__mr.setMic({sel},{(o.Mic ? "true" : "false")})", ct);
        for (int i = 0; i < 3; i++) { await AgentAsync(cdp, $"__mr.click({sel}.dismiss)", ct); await Task.Delay(300, ct); }

        if (!string.IsNullOrWhiteSpace(o.Layout))
        {
            var res = await AgentAsync(cdp, $"__mr.setLayout({sel},{JsonSerializer.Serialize(o.Layout)})", ct);
            log.LogInformation("[{Role}] Layout {L}: {R}", o.Role, o.Layout, res.ToString());
        }
    }

    public async Task<MeetState> GetStateAsync(ScreenRole role, CancellationToken ct)
    {
        var cdp = await chrome.GetCdpAsync(role, ct);
        var r = await AgentAsync(cdp, $"__mr.state({LoadSelectorsJson()})", ct);
        if (r.ValueKind != JsonValueKind.Object) return new MeetState(false, false, false, false, null);
        return new MeetState(r.GetProperty("inCall").GetBoolean(), r.GetProperty("micOn").GetBoolean(),
            r.GetProperty("camOn").GetBoolean(), r.GetProperty("ended").GetBoolean(), r.GetProperty("title").GetString());
    }

    public async Task SetMicAsync(ScreenRole role, bool on, CancellationToken ct)
    {
        var cdp = await chrome.GetCdpAsync(role, ct);
        await AgentAsync(cdp, $"__mr.setMic({LoadSelectorsJson()},{(on ? "true" : "false")})", ct);
    }

    public async Task LeaveAsync(ScreenRole role, CancellationToken ct)
    {
        try
        {
            var cdp = await chrome.GetCdpAsync(role, ct);
            await AgentAsync(cdp, $"__mr.leave({LoadSelectorsJson()})", ct);
            await Task.Delay(1200, ct);
            await cdp.NavigateAsync(chrome.IdleUrl(role), ct);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "[{Role}] Leaving failed, resetting the page", role);
            try { await chrome.ResetCdpAsync(role); var c = await chrome.GetCdpAsync(role, ct); await c.NavigateAsync(chrome.IdleUrl(role), ct); } catch { }
        }
        await chrome.ResetCdpAsync(role);
    }

    private static async Task<JsonElement> AgentAsync(CdpClient cdp, string call, CancellationToken ct)
    {
        var agent = await AgentSource();
        try { return await cdp.EvaluateAsync($"{agent}\n{call}", ct); }
        catch (InvalidOperationException) { return default; } // page is reloading
    }

    private static string? _agentCache;
    private static async Task<string> AgentSource() =>
        _agentCache ??= await File.ReadAllTextAsync(Path.Combine(AssetDir, "meet-agent.js"));
}
