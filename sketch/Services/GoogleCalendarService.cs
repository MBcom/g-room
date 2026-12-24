using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MeetRoom.Config;

namespace MeetRoom.Services;

public sealed record RoomEvent(string Id, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, string? MeetUrl, string? Organizer, bool Private);

/// <summary>
/// Liest den Raumkalender über die Google Calendar REST-API.
/// Auth: Service-Account mit Domain-Wide-Delegation (Scope calendar.readonly), JWT wird selbst signiert (RS256) – keine SDK-Abhängigkeit.
/// </summary>
public sealed class GoogleCalendarService(ConfigStore store, IHttpClientFactory http, ILogger<GoogleCalendarService> log)
{
    private const string Scope = "https://www.googleapis.com/auth/calendar.readonly";
    private string? _token;
    private DateTimeOffset _tokenExp;
    private List<RoomEvent> _cache = new();
    private DateTimeOffset _cacheAt;
    private int _cacheDays;
    private readonly SemaphoreSlim _lock = new(1, 1);
    public string? LastError { get; private set; }

    /// <summary>Termine von heute 00:00 bis zum Ende des Tages <paramref name="days"/>-1 (lokale Zeit), 60 s gecacht.</summary>
    public async Task<IReadOnlyList<RoomEvent>> GetTodayAsync(bool force = false, CancellationToken ct = default)
    {
        var all = await GetRangeAsync(Math.Max(1, store.Current.Info.DaysAhead), force, ct);
        var end = new DateTimeOffset(DateTime.Today.AddDays(1));
        return all.Where(e => e.Start < end).ToList();
    }

    public async Task<IReadOnlyList<RoomEvent>> GetRangeAsync(int days, bool force = false, CancellationToken ct = default)
    {
        var cfg = store.Current.Calendar;
        days = Math.Clamp(days, 1, 14);
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.CalendarId)) return Array.Empty<RoomEvent>();
        if (!force && _cacheDays >= days && DateTimeOffset.Now - _cacheAt < TimeSpan.FromSeconds(60)) return Slice(days);

        await _lock.WaitAsync(ct);
        try
        {
            if (!force && _cacheDays >= days && DateTimeOffset.Now - _cacheAt < TimeSpan.FromSeconds(60)) return Slice(days);
            var token = await GetTokenAsync(cfg, ct);
            var dayStart = new DateTimeOffset(DateTime.Today);
            var url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(cfg.CalendarId)}/events" +
                      $"?singleEvents=true&orderBy=startTime&maxResults=250" +
                      $"&timeMin={Uri.EscapeDataString(dayStart.ToString("o"))}&timeMax={Uri.EscapeDataString(dayStart.AddDays(days).ToString("o"))}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await http.CreateClient().SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Calendar API {(int)resp.StatusCode}: {body[..Math.Min(300, body.Length)]}");

            _cache = Parse(body);
            _cacheAt = DateTimeOffset.Now;
            _cacheDays = days;
            LastError = null;
            return Slice(days);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            log.LogWarning("Kalender konnte nicht geladen werden: {Msg}", ex.Message);
            return Slice(days);
        }
        finally { _lock.Release(); }
    }

    private IReadOnlyList<RoomEvent> Slice(int days)
    {
        var end = new DateTimeOffset(DateTime.Today.AddDays(days));
        return _cache.Where(e => e.Start < end).ToList();
    }

    private static List<RoomEvent> Parse(string json)
    {
        var list = new List<RoomEvent>();
        foreach (var e in JsonNode.Parse(json)!["items"]?.AsArray() ?? new JsonArray())
        {
            if (e is null || (string?)e["status"] == "cancelled") continue;
            // Raum hat abgelehnt → nicht anzeigen
            var attendees = e["attendees"]?.AsArray();
            var self = attendees?.FirstOrDefault(a => (bool?)a?["self"] == true || (bool?)a?["resource"] == true);
            if ((string?)self?["responseStatus"] == "declined") continue;

            var allDay = e["start"]?["date"] != null;
            var start = allDay ? DateTimeOffset.Parse((string)e["start"]!["date"]!) : DateTimeOffset.Parse((string)e["start"]!["dateTime"]!);
            var end = allDay ? DateTimeOffset.Parse((string)e["end"]!["date"]!) : DateTimeOffset.Parse((string)e["end"]!["dateTime"]!);
            var isPrivate = (string?)e["visibility"] is "private" or "confidential";

            string? meet = (string?)e["hangoutLink"];
            meet ??= e["conferenceData"]?["entryPoints"]?.AsArray()
                .FirstOrDefault(p => (string?)p?["entryPointType"] == "video" && ((string?)p?["uri"] ?? "").Contains("meet.google.com"))?["uri"]?.GetValue<string>();

            list.Add(new RoomEvent(
                (string)e["id"]!,
                isPrivate ? "Privater Termin" : ((string?)e["summary"] ?? "(ohne Titel)"),
                start, end, allDay, meet,
                isPrivate ? null : ((string?)e["organizer"]?["displayName"] ?? (string?)e["organizer"]?["email"]),
                isPrivate));
        }
        return list;
    }

    private async Task<string> GetTokenAsync(CalendarSettings cfg, CancellationToken ct)
    {
        if (_token != null && DateTimeOffset.UtcNow < _tokenExp.AddMinutes(-5)) return _token;

        var sa = JsonNode.Parse(await File.ReadAllTextAsync(cfg.ServiceAccountJsonPath, ct))!;
        var clientEmail = (string)sa["client_email"]!;
        var tokenUri = (string?)sa["token_uri"] ?? "https://oauth2.googleapis.com/token";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var claims = new Dictionary<string, object> { ["iss"] = clientEmail, ["scope"] = Scope, ["aud"] = tokenUri, ["iat"] = now, ["exp"] = now + 3600 };
        if (!string.IsNullOrWhiteSpace(cfg.ImpersonateUser)) claims["sub"] = cfg.ImpersonateUser;
        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(claims));

        using var rsa = RSA.Create();
        rsa.ImportFromPem((string)sa["private_key"]!);
        var sig = B64(rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var jwt = $"{header}.{payload}.{sig}";

        using var resp = await http.CreateClient().PostAsync(tokenUri, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
            ["assertion"] = jwt
        }), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Token: {body}");
        var tok = JsonNode.Parse(body)!;
        _token = (string)tok["access_token"]!;
        _tokenExp = DateTimeOffset.UtcNow.AddSeconds((int?)tok["expires_in"] ?? 3600);
        return _token;
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
