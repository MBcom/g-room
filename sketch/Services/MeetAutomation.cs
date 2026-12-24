using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeetRoom.Config;
using MeetRoom.Infrastructure;

namespace MeetRoom.Services;

public sealed record JoinOptions(ScreenRole Role, string MeetUrl, bool Mic, bool Cam, string? CameraLabel, string Layout);
public sealed record MeetState(bool InCall, bool MicOn, bool CamOn, bool Ended, string? Title);

/// <summary>Steuert Google Meet in einer Chrome-Instanz per CDP + injiziertem DOM-Agent.</summary>
public sealed class MeetAutomation(ChromeManager chrome, ConfigStore store, ILogger<MeetAutomation> log)
{
    private static readonly string AssetDir = Path.Combine(AppContext.BaseDirectory, "Assets");
    private static readonly Regex MeetCode = new(@"^[a-z]{3}-[a-z]{4}-[a-z]{3}$", RegexOptions.Compiled);

    public string SelectorsPath => Path.Combine(store.DataDir, "meet-selectors.json");

    public string LoadSelectorsJson()
    {
        var p = File.Exists(SelectorsPath) ? SelectorsPath : Path.Combine(AssetDir, "meet-selectors.json");
        var node = JsonNode.Parse(File.ReadAllText(p))!.AsObject();
        node.Remove("_info");
        return node.ToJsonString();
    }

    /// <summary>Akzeptiert nur echte Meet-Links/-Codes – der Touch-Endpunkt kann so keine beliebigen URLs öffnen.</summary>
    public static string? NormalizeMeetUrl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var s = input.Trim().ToLowerInvariant();
        if (MeetCode.IsMatch(s)) return $"https://meet.google.com/{s}";
        if (Regex.IsMatch(s, "^[a-z]{10}$")) return $"https://meet.google.com/{s[..3]}-{s[3..7]}-{s[7..]}";
        if (Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host == "meet.google.com")
        {
            var code = u.AbsolutePath.Trim('/');
            if (MeetCode.IsMatch(code) || code.StartsWith("lookup/")) return $"https://meet.google.com/{code}";
        }
        return null;
    }

    public async Task JoinAsync(JoinOptions o, CancellationToken ct)
    {
        // Neue CDP-Session → altes Init-Skript verschwindet, neues mit richtiger Kamera wird gesetzt
        await chrome.ResetCdpAsync(o.Role);
        var cdp = await chrome.GetCdpAsync(o.Role, ct);
        var filter = File.ReadAllText(Path.Combine(AssetDir, "device-filter.js"))
            .Replace("__CAM__", JsonSerializer.Serialize(o.CameraLabel ?? ""))
            .Replace("__MIC__", JsonSerializer.Serialize(AudioService.MicLabel));
        await cdp.AddInitScriptAsync(filter, ct);

        var lang = store.Current.MeetLanguage;
        var url = o.MeetUrl + (o.MeetUrl.Contains('?') ? "&" : "?") + "hl=" + Uri.EscapeDataString(lang);
        log.LogInformation("[{Role}] Öffne {Url}", o.Role, url);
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
            if (s != last) { log.LogInformation("[{Role}] Meet-Status: {S}", o.Role, s); last = s; }

            switch (s)
            {
                case "in-call":
                    await AfterJoinAsync(cdp, sel, o, ct);
                    return;
                case "denied":
                    throw new InvalidOperationException("Beitritt abgelehnt");
                case "ended":
                    throw new InvalidOperationException("Meeting nicht verfügbar/beendet");
                case "waiting":
                case "clicked-join":
                    loadDeadline = DateTime.MaxValue;
                    if (DateTime.UtcNow > admissionDeadline) throw new TimeoutException("Niemand hat den Raum eingelassen");
                    break;
                default:
                    if (DateTime.UtcNow > loadDeadline)
                        throw new TimeoutException("Meet-Vorschauseite nicht erkannt – Selektoren prüfen / Profil angemeldet?");
                    break;
            }
            await Task.Delay(s is "loading" or "waiting" or "clicked-join" ? 1000 : 400, ct);
        }
    }

    private async Task AfterJoinAsync(CdpClient cdp, string sel, JoinOptions o, CancellationToken ct)
    {
        await Task.Delay(2000, ct);
        // Mic-/Kamera-Zustand im Call sicherstellen (Meet merkt sich Zustände teils pro Profil)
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
            log.LogWarning(ex, "[{Role}] Verlassen fehlgeschlagen – Seite wird zurückgesetzt", role);
            try { await chrome.ResetCdpAsync(role); var c = await chrome.GetCdpAsync(role, ct); await c.NavigateAsync(chrome.IdleUrl(role), ct); } catch { }
        }
        await chrome.ResetCdpAsync(role);
    }

    private static async Task<JsonElement> AgentAsync(CdpClient cdp, string call, CancellationToken ct)
    {
        var agent = await AgentSource();
        try { return await cdp.EvaluateAsync($"{agent}\n{call}", ct); }
        catch (InvalidOperationException) { return default; } // Seite lädt gerade neu
    }

    private static string? _agentCache;
    private static async Task<string> AgentSource() =>
        _agentCache ??= await File.ReadAllTextAsync(Path.Combine(AssetDir, "meet-agent.js"));
}
