using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MeetRoom.Config;
using MeetRoom.Infrastructure;
using MeetRoom.Services;

var builder = WebApplication.CreateBuilder(args);
var section = builder.Configuration.GetSection("MeetRoom");
var dataDir = Environment.GetEnvironmentVariable("MEETROOM_DATA") ?? section["DataDir"] ?? "/var/lib/meetroom";
var adminUser = section["AdminUser"] ?? "admin";
var adminPass = Environment.GetEnvironmentVariable("MEETROOM_ADMIN_PASSWORD") ?? section["AdminPassword"] ?? "change-me";

var logBuffer = new LogBuffer();
builder.Logging.AddProvider(new LogBufferProvider(logBuffer));
builder.Services.AddSingleton(logBuffer);
builder.Services.AddHttpClient();
builder.Services.AddSingleton(new ConfigStore(dataDir));
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

void AddHosted<T>() where T : class, IHostedService
{
    builder.Services.AddSingleton<T>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<T>());
}
AddHosted<AudioService>();
AddHosted<VideoPipelineService>();
AddHosted<ChromeManager>();
AddHosted<RoomOrchestrator>();
builder.Services.AddSingleton<MeetAutomation>();
builder.Services.AddSingleton<GoogleCalendarService>();

var app = builder.Build();
var log = app.Services.GetRequiredService<ILogger<Program>>();
if (adminPass == "change-me") log.LogWarning("Standard-Adminpasswort aktiv – MEETROOM_ADMIN_PASSWORD setzen!");

// ---------- Auth: Admin = Basic Auth; Touch-API nur von localhost (Kiosk) oder mit Admin-Login ----------
bool IsAdmin(HttpContext ctx)
{
    var h = ctx.Request.Headers.Authorization.ToString();
    if (!h.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
    try
    {
        var raw = Encoding.UTF8.GetString(Convert.FromBase64String(h[6..]));
        var idx = raw.IndexOf(':');
        if (idx < 0) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(raw[..idx]), Encoding.UTF8.GetBytes(adminUser))
             & CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(raw[(idx + 1)..]), Encoding.UTF8.GetBytes(adminPass));
    }
    catch { return false; }
}
bool IsLocal(HttpContext ctx) => ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);

// Raum-Tablets / Türschilder authentifizieren sich mit ihrem Geräte-Token (Header X-Room-Token oder ?token=)
PanelDevice? PanelFor(HttpContext ctx)
{
    var tok = ctx.Request.Headers["X-Room-Token"].ToString();
    if (string.IsNullOrEmpty(tok)) tok = ctx.Request.Query["token"].ToString();
    if (string.IsNullOrEmpty(tok) || tok.Length < 16) return null;
    var given = Encoding.UTF8.GetBytes(tok);
    return app.Services.GetRequiredService<ConfigStore>().Current.Panels
        .FirstOrDefault(p => p.Enabled && p.Token.Length == tok.Length && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p.Token), given));
}

app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "";
    var needsAdmin = path.StartsWith("/admin") || path.StartsWith("/api/admin");
    // Bedienen: Kiosk am Raum-PC, Admin oder ein Touch-Panel. Lesen (Status, Kalender, Info): zusätzlich Info-Panels.
    var control = path.StartsWith("/api/meeting");
    var read = path.StartsWith("/api/status") || path.StartsWith("/api/calendar") || path.StartsWith("/api/room");
    bool allowed = true;
    if (needsAdmin) allowed = IsAdmin(ctx);
    else if (control || read)
    {
        var panel = IsLocal(ctx) || IsAdmin(ctx) ? null : PanelFor(ctx);
        allowed = IsLocal(ctx) || IsAdmin(ctx) || (panel != null && (read || panel.Kind == PanelKind.Touch));
    }
    if (!allowed)
    {
        ctx.Response.StatusCode = 401;
        ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"MeetRoom Admin\"";
        return;
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/", () => Results.Redirect("/touch/"));

// ---------- Öffentlich / Kiosk ----------
app.MapGet("/api/status", (RoomOrchestrator o, ConfigStore s, VideoPipelineService v, ChromeManager c, AudioService a, GoogleCalendarService cal) => new
{
    room = s.Current.RoomName,
    state = o.State.ToString(),
    meeting = o.Current,
    error = o.LastError,
    micMuted = o.MicMuted,
    cameras = v.Status,
    browsers = c.Status,
    audio = a.State,
    calendarError = cal.LastError,
    now = DateTimeOffset.Now
});

app.MapGet("/api/calendar/today", async (GoogleCalendarService cal, ConfigStore s, bool? force) =>
{
    var events = await cal.GetTodayAsync(force ?? false);
    var startBefore = s.Current.Meet.StartMinutesBefore;
    var now = DateTimeOffset.Now;
    return events.Select(e => new
    {
        e.Id, e.Title, e.Start, e.End, e.AllDay, e.Organizer, e.Private,
        hasMeet = e.MeetUrl != null,
        // Link nicht an den Client geben – Start erfolgt über die Event-ID
        current = now >= e.Start && now < e.End,
        joinable = e.MeetUrl != null && now >= e.Start.AddMinutes(-startBefore) && now < e.End,
        past = now >= e.End
    });
});

// Raum-Info / Türschild: Belegung jetzt, nächster Termin, Termine der kommenden Tage. Ohne Meet-Links.
app.MapGet("/api/room/info", async (int? days, GoogleCalendarService cal, ConfigStore s, RoomOrchestrator o) =>
{
    var cfg = s.Current;
    var n = Math.Clamp(days ?? cfg.Info.DaysAhead, 1, 14);
    var events = (await cal.GetRangeAsync(n)).Where(e => !e.AllDay).OrderBy(e => e.Start).ToList();
    var now = DateTimeOffset.Now;
    object Ev(RoomEvent e) => new
    {
        e.Id,
        title = e.Private || !cfg.Info.ShowTitles ? (e.Private ? "Privater Termin" : "Belegt") : e.Title,
        organizer = e.Private || !cfg.Info.ShowOrganizer ? null : e.Organizer,
        e.Start, e.End, e.Private,
        current = now >= e.Start && now < e.End,
        past = now >= e.End,
        hasMeet = e.MeetUrl != null
    };

    var current = events.FirstOrDefault(e => now >= e.Start && now < e.End);
    var next = events.FirstOrDefault(e => e.Start > now);
    // Belegt bis: zusammenhängende Termine ab dem aktuellen zusammenfassen
    DateTimeOffset? busyUntil = null;
    if (current != null)
    {
        busyUntil = current.End;
        foreach (var e in events.Where(e => e.Start > current.Start))
            if (e.Start <= busyUntil.Value.AddMinutes(5)) busyUntil = e.End > busyUntil ? e.End : busyUntil; else break;
    }
    var status = current != null ? "busy" : next != null && next.Start - now <= TimeSpan.FromMinutes(15) ? "soon" : "free";

    return Results.Ok(new
    {
        room = cfg.RoomName,
        now,
        status,
        busyUntil,
        freeUntil = current == null ? next?.Start : null,
        current = current is null ? null : Ev(current),
        next = next is null ? null : Ev(next),
        inCall = o.State == RoomState.InCall,
        days = Enumerable.Range(0, n).Select(i =>
        {
            var d = DateTime.Today.AddDays(i);
            return new
            {
                date = d.ToString("yyyy-MM-dd"),
                events = events.Where(e => e.Start.LocalDateTime.Date == d).Select(Ev).ToList()
            };
        }),
        calendarError = cal.LastError
    });
});

app.MapPost("/api/meeting/start", async (StartRequest req, RoomOrchestrator o, GoogleCalendarService cal) =>
{
    try
    {
        if (!string.IsNullOrEmpty(req.EventId))
        {
            var ev = (await cal.GetTodayAsync()).FirstOrDefault(e => e.Id == req.EventId);
            if (ev?.MeetUrl is null) return Results.BadRequest(new { error = "Termin hat keinen Meet-Link" });
            await o.StartAsync(ev.MeetUrl, ev.Title, ev.End);
        }
        else await o.StartAsync(req.Code ?? "", "Ad-hoc-Meeting", null);
        return Results.Ok(new { state = o.State.ToString() });
    }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapPost("/api/meeting/end", async (RoomOrchestrator o) => { await o.EndAsync(); return Results.Ok(); });
app.MapPost("/api/meeting/mic/toggle", async (RoomOrchestrator o) => Results.Ok(new { muted = await o.ToggleMicAsync() }));

// ---------- Admin ----------
app.MapGet("/api/admin/config", (ConfigStore s) => s.GetMasked());
app.MapPut("/api/admin/config", (RoomConfig cfg, ConfigStore s) =>
{
    var dupPorts = cfg.Screens.GroupBy(x => x.DebugPort).Any(g => g.Count() > 1);
    var dupDev = cfg.Cameras.GroupBy(x => x.Device).Any(g => g.Count() > 1);
    if (dupPorts || dupDev) return Results.BadRequest(new { error = "Debug-Ports und Kamera-Geräte müssen eindeutig sein" });
    s.Save(cfg);
    return Results.Ok();
});

app.MapPost("/api/admin/apply", async (string? part, AudioService a, VideoPipelineService v, ChromeManager c, RoomOrchestrator o) =>
{
    await o.EndAsync();
    if (part is null or "audio") await a.ApplyAsync();
    if (part is null or "video") await v.RestartAsync();
    if (part is null or "browsers") await c.RestartAllAsync();
    return Results.Ok();
});

app.MapPost("/api/admin/screens/{role}/login", async (ScreenRole role, bool enable, ChromeManager c) =>
{
    await c.SetLoginModeAsync(role, enable);
    return Results.Ok();
});

app.MapGet("/api/admin/cameras/{id}/snapshot", async (string id, ConfigStore s) =>
{
    var cam = s.Current.Cameras.FirstOrDefault(c => c.Id == id);
    if (cam is null) return Results.NotFound();
    var img = await VideoPipelineService.SnapshotAsync(cam);
    return img is null ? Results.Problem("Kein Bild – IP, Port, Pfad oder Zugangsdaten prüfen") : Results.File(img, "image/jpeg");
});

app.MapGet("/api/admin/devices", async () =>
{
    var v4l2 = Directory.Exists("/sys/class/video4linux")
        ? Directory.GetDirectories("/sys/class/video4linux").Select(d => new
        {
            device = "/dev/" + Path.GetFileName(d),
            name = File.Exists(Path.Combine(d, "name")) ? File.ReadAllText(Path.Combine(d, "name")).Trim() : ""
        }).OrderBy(x => x.device).ToList<object>()
        : new List<object>();

    var monitors = new List<object>();
    var (_, xr) = await ProcessRunner.ExecAsync("xrandr", new[] { "--listmonitors" },
        env: new Dictionary<string, string> { ["DISPLAY"] = app.Services.GetRequiredService<ConfigStore>().Current.XDisplay });
    // " 0: +*HDMI-1 1920/527x1080/296+0+0  HDMI-1"
    foreach (Match m in Regex.Matches(xr, @"^\s*\d+:\s+\S+\s+(\d+)/\d+x(\d+)/\d+\+(\d+)\+(\d+)\s+(\S+)", RegexOptions.Multiline))
        monitors.Add(new { name = m.Groups[5].Value, width = int.Parse(m.Groups[1].Value), height = int.Parse(m.Groups[2].Value), x = int.Parse(m.Groups[3].Value), y = int.Parse(m.Groups[4].Value) });

    return new
    {
        audioSources = await AudioService.ListSourcesAsync(),
        audioSinks = await AudioService.ListSinksAsync(),
        videoDevices = v4l2,
        monitors
    };
});

app.MapGet("/api/admin/selectors", (MeetAutomation m) =>
    Results.Text(File.Exists(m.SelectorsPath) ? File.ReadAllText(m.SelectorsPath) : File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "meet-selectors.json")), "application/json"));
app.MapPut("/api/admin/selectors", async (HttpRequest req, MeetAutomation m) =>
{
    var body = await new StreamReader(req.Body).ReadToEndAsync();
    try { JsonNode.Parse(body); } catch (JsonException ex) { return Results.BadRequest(new { error = ex.Message }); }
    await File.WriteAllTextAsync(m.SelectorsPath, body);
    return Results.Ok();
});

// Panels (Raum-Tablet / Türschild): Token wird hier erzeugt, das Gerät öffnet die zurückgegebene URL
app.MapPost("/api/admin/panels", (PanelRequest req, ConfigStore s, HttpContext ctx) =>
{
    var cfg = s.Current;
    var panel = new PanelDevice
    {
        Name = string.IsNullOrWhiteSpace(req.Name) ? (req.Kind == PanelKind.Info ? "Türschild" : "Raum-Tablet") : req.Name.Trim(),
        Kind = req.Kind,
        Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=')
    };
    cfg.Panels.Add(panel);
    s.Save(cfg);
    var path = panel.Kind == PanelKind.Info ? "info" : "touch";
    return Results.Ok(new { panel, url = $"{ctx.Request.Scheme}://{ctx.Request.Host}/{path}/?token={panel.Token}" });
});
app.MapDelete("/api/admin/panels/{id}", (string id, ConfigStore s) =>
{
    var cfg = s.Current;
    cfg.Panels.RemoveAll(p => p.Id == id);
    s.Save(cfg);
    return Results.Ok();
});

app.MapGet("/api/admin/logs", (LogBuffer b) => b.Snapshot());
app.MapPost("/api/admin/calendar/test", async (GoogleCalendarService cal) =>
{
    var ev = await cal.GetTodayAsync(force: true);
    return Results.Ok(new { count = ev.Count, error = cal.LastError });
});

app.Run();

public sealed record StartRequest(string? EventId, string? Code);
public sealed record PanelRequest(string? Name, PanelKind Kind);
