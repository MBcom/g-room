using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using GRoom.Config;

namespace GRoom.Services;

public sealed record RoomEvent(string Id, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, string? MeetUrl, string? Organizer, bool Private);

/// <summary>
/// Reads the room calendar through the Google Calendar REST API.
/// Auth: service account with domain-wide delegation (scope calendar.readonly).
/// </summary>
public sealed class GoogleCalendarService(ConfigStore store, IHttpClientFactory http, ILogger<GoogleCalendarService> log)
{
    public const string PrivateTitle = "Private meeting";
    private const string Scope = "https://www.googleapis.com/auth/calendar.readonly";
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(60);

    private string? _token;
    private string? _tokenKey;
    private DateTimeOffset _tokenExp;
    private List<RoomEvent> _cache = new();
    private string? _cacheKey;
    private DateTimeOffset _cacheAt;
    private int _cacheDays;
    private readonly SemaphoreSlim _lock = new(1, 1);
    public string? LastError { get; private set; }

    public async Task<IReadOnlyList<RoomEvent>> GetTodayAsync(bool force = false, CancellationToken ct = default)
    {
        var all = await GetRangeAsync(Math.Max(1, store.Current.Info.DaysAhead), force, ct);
        var end = new DateTimeOffset(DateTime.Today.AddDays(1));
        return all.Where(e => e.Start < end).ToList();
    }

    /// <summary>Events from today 00:00 (local time) covering <paramref name="days"/> days, cached for 60 s.</summary>
    public async Task<IReadOnlyList<RoomEvent>> GetRangeAsync(int days, bool force = false, CancellationToken ct = default)
    {
        var cfg = store.Current.Calendar;
        days = Math.Clamp(days, 1, 14);
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.CalendarId))
        {
            LastError = null;
            return Array.Empty<RoomEvent>();
        }
        var keyPath = string.IsNullOrWhiteSpace(cfg.ServiceAccountJsonPath) ? Path.Combine(store.DataDir, "service-account.json") : cfg.ServiceAccountJsonPath;
        var tokenKey = $"{keyPath}\n{cfg.ImpersonateUser}";
        var cacheKey = $"{tokenKey}\n{cfg.CalendarId}";
        bool Fresh() => !force && _cacheKey == cacheKey && _cacheDays >= days && DateTimeOffset.Now - _cacheAt < CacheTime;

        if (Fresh()) return Slice(days);
        await _lock.WaitAsync(ct);
        try
        {
            if (Fresh()) return Slice(days);
            // Never show another calendar's events after a configuration change
            if (_cacheKey != cacheKey) { _cache = new(); _cacheDays = 0; _cacheKey = cacheKey; }

            var token = await GetTokenAsync(keyPath, cfg.ImpersonateUser, tokenKey, ct);
            var dayStart = new DateTimeOffset(DateTime.Today);
            var url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(cfg.CalendarId)}/events" +
                      $"?singleEvents=true&orderBy=startTime&maxResults=250" +
                      $"&timeMin={Uri.EscapeDataString(dayStart.ToString("o"))}&timeMax={Uri.EscapeDataString(dayStart.AddDays(days).ToString("o"))}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await http.CreateClient().SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode == 401) _token = null;
                throw new InvalidOperationException($"Calendar API {(int)resp.StatusCode}: {body[..Math.Min(300, body.Length)]}");
            }

            _cache = Parse(body);
            _cacheAt = DateTimeOffset.Now;
            _cacheDays = days;
            LastError = null;
            return Slice(days);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LastError = ex.Message;
            log.LogWarning("Calendar could not be loaded: {Msg}", ex.Message);
            return Slice(days);
        }
        finally { _lock.Release(); }
    }

    private IReadOnlyList<RoomEvent> Slice(int days)
    {
        // The lower bound matters when a stale cache is served across midnight
        var start = new DateTimeOffset(DateTime.Today);
        var end = new DateTimeOffset(DateTime.Today.AddDays(days));
        return _cache.Where(e => e.End > start && e.Start < end).ToList();
    }

    internal static List<RoomEvent> Parse(string json)
    {
        var list = new List<RoomEvent>();
        foreach (var e in JsonNode.Parse(json)!["items"]?.AsArray() ?? new JsonArray())
        {
            if (e is null || (string?)e["status"] == "cancelled") continue;
            if (e["start"] is not { } s || e["end"] is not { } f) continue;

            // Hide events this room declined. "self" is this calendar; other rooms on the invite are resources as well.
            var attendees = e["attendees"]?.AsArray();
            var self = attendees?.FirstOrDefault(a => (bool?)a?["self"] == true) ?? attendees?.FirstOrDefault(a => (bool?)a?["resource"] == true);
            if ((string?)self?["responseStatus"] == "declined") continue;

            var allDay = s["date"] != null;
            var start = DateTimeOffset.Parse((string)(allDay ? s["date"] : s["dateTime"])!);
            var end = DateTimeOffset.Parse((string)(allDay ? f["date"] : f["dateTime"])!);
            var isPrivate = (string?)e["visibility"] is "private" or "confidential";

            var meet = (string?)e["hangoutLink"];
            meet ??= (string?)e["conferenceData"]?["entryPoints"]?.AsArray()
                .FirstOrDefault(p => (string?)p?["entryPointType"] == "video" && ((string?)p?["uri"] ?? "").Contains("meet.google.com"))?["uri"];

            list.Add(new RoomEvent(
                (string)e["id"]!,
                isPrivate ? PrivateTitle : ((string?)e["summary"] ?? "(no title)"),
                start, end, allDay, meet,
                isPrivate ? null : ((string?)e["organizer"]?["displayName"] ?? (string?)e["organizer"]?["email"]),
                isPrivate));
        }
        return list;
    }

    private async Task<string> GetTokenAsync(string keyPath, string impersonate, string key, CancellationToken ct)
    {
        if (_token != null && _tokenKey == key && DateTimeOffset.UtcNow < _tokenExp.AddMinutes(-5)) return _token;

        var sa = JsonNode.Parse(await File.ReadAllTextAsync(keyPath, ct))!;
        var tokenUri = (string?)sa["token_uri"] ?? "https://oauth2.googleapis.com/token";
        if ((string?)sa["client_email"] is not { } email || (string?)sa["private_key"] is not { } pem)
            throw new InvalidOperationException($"{keyPath} is not a service account key");
        var jwt = GoogleJwt.Create(email, tokenUri, Scope, impersonate, pem, DateTimeOffset.UtcNow);

        using var resp = await http.CreateClient().PostAsync(tokenUri, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
            ["assertion"] = jwt
        }), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Token request failed: {body[..Math.Min(300, body.Length)]}");
        var tok = JsonNode.Parse(body)!;
        _token = (string)tok["access_token"]!;
        _tokenKey = key;
        _tokenExp = DateTimeOffset.UtcNow.AddSeconds((int?)tok["expires_in"] ?? 3600);
        return _token;
    }
}
