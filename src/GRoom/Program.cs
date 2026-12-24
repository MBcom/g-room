using System.Security.Cryptography;
using GRoom.Config;
using GRoom.Infrastructure;
using GRoom.Services;

// The package runs /usr/lib/g-room/GRoom from any working directory: resolve everything next to the binary
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
var environment = AppEnvironment.Resolve(
    Environment.GetEnvironmentVariable,
    AppEnvironment.ReadEnvFile(AppEnvironment.DefaultEnvFile),
    builder.Configuration,
    new ConfigurationBuilder().AddCommandLine(args).Build()["urls"]);
builder.WebHost.UseUrls(environment.Urls);

var generatedPassword = environment.AdminPassword is null;
var adminPassword = environment.AdminPassword ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(9)).ToLowerInvariant();
var store = new ConfigStore(environment.DataDir, environment.ConfigFile);
var panelTracker = new PanelTracker();
var access = new AccessPolicy(environment.AdminUser, adminPassword, store, panelTracker);

var logBuffer = new LogBuffer();
builder.Logging.AddProvider(new LogBufferProvider(logBuffer));
builder.Services.AddSingleton(logBuffer);
builder.Services.AddSingleton(environment);
builder.Services.AddSingleton(store);
builder.Services.AddHttpClient();
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

void AddHosted<T>() where T : class, IHostedService
{
    builder.Services.AddSingleton<T>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<T>());
}
builder.Services.AddSingleton<XDisplay>();
AddHosted<AudioService>();
AddHosted<VideoPipelineService>();
AddHosted<ChromeManager>();
AddHosted<RoomOrchestrator>();
builder.Services.AddSingleton<MeetAutomation>();
builder.Services.AddSingleton<IMeetAutomation>(sp => sp.GetRequiredService<MeetAutomation>());
builder.Services.AddSingleton<GoogleCalendarService>();

var app = builder.Build();
if (generatedPassword)
    app.Logger.LogWarning("GROOM_ADMIN_PASSWORD is not set. Password for this run: {User} / {Password}", environment.AdminUser, adminPassword);
if (store.LoadWarning is { } warning) app.Logger.LogError("{Warning}", warning);

app.Use(async (ctx, next) =>
{
    // Browsers attach cached basic-auth credentials (and the kiosk its loopback address) to requests other sites trigger
    if (!HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Headers["Sec-Fetch-Site"] == "cross-site")
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (!access.IsAllowed(ctx))
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        // A tablet with a revoked token should show our message, not the browser's login dialog
        if (AccessPolicy.TokenOf(ctx).Length == 0) ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"G-Room Admin\"";
        return;
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Kiosk browsers run for months; make them revalidate after an update
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache"
});
app.MapGet("/", () => Results.Redirect("/touch/"));

// ---------- Kiosk and panels ----------
app.MapGet("/api/status", (RoomOrchestrator o, VideoPipelineService v, ChromeManager c, AudioService a, GoogleCalendarService cal) =>
{
    var cfg = store.Current;
    return new
    {
        room = cfg.RoomName,
        lang = cfg.UiLanguage,
        state = o.State.ToString(),
        meeting = o.Current is { } m ? new { m.Title, m.StartedAt, m.ScheduledEnd, m.LeaveAt } : null,
        error = o.LastError,
        micMuted = o.MicMuted,
        volume = a.VolumePercent,
        cameras = v.Status,
        browsers = c.Status,
        audio = a.State,
        calendarEnabled = cfg.Calendar.Enabled,
        calendarError = cal.LastError,
        now = DateTimeOffset.Now
    };
});

app.MapGet("/api/calendar/today", async (GoogleCalendarService cal, bool? force) =>
{
    var events = await cal.GetTodayAsync(force ?? false);
    var now = DateTimeOffset.Now;
    return events.Select(e => RoomViews.ToTouch(e, now, store.Current.Meet.StartMinutesBefore));
});

// Door sign: occupancy now, next meeting, meetings of the coming days
app.MapGet("/api/room/info", async (int? days, GoogleCalendarService cal, RoomOrchestrator o) =>
{
    var cfg = store.Current;
    var n = Math.Clamp(days ?? cfg.Info.DaysAhead, 1, 14);
    return RoomViews.BuildInfo(cfg, await cal.GetRangeAsync(n), DateTimeOffset.Now, n, o.State == RoomState.InCall, cal.LastError != null);
});

// Meet code for the idle presentation display, so people in the room can join from a laptop. Room PC only.
app.MapGet("/api/room/present", async (GoogleCalendarService cal, RoomOrchestrator o) =>
{
    var cfg = store.Current;
    string? code = null, title = null;
    if (cfg.Info.ShowMeetCode)
    {
        var now = DateTimeOffset.Now;
        if (o.Current is { } active) { if (!active.Private) (code, title) = (MeetAutomation.CodeOf(active.Url), active.Title); }
        else if ((await cal.GetTodayAsync()).FirstOrDefault(e => !e.AllDay && !e.Private && RoomViews.ToTouch(e, now, cfg.Meet.StartMinutesBefore).Joinable) is { } ev)
            (code, title) = (MeetAutomation.CodeOf(ev.MeetUrl), ev.Title);
    }
    return new { code, title };
});

app.MapPost("/api/meeting/start", async (StartRequest req, RoomOrchestrator o, GoogleCalendarService cal) =>
{
    try
    {
        TimeSpan? leaveAfter = req.LeaveAfterSeconds is { } s ? TimeSpan.FromSeconds(Math.Clamp(s, 10, 3600)) : null;
        if (!string.IsNullOrEmpty(req.EventId))
        {
            var ev = (await cal.GetTodayAsync()).FirstOrDefault(e => e.Id == req.EventId);
            if (ev?.MeetUrl is null) return Results.BadRequest(new { error = "This meeting has no Meet link" });
            await o.StartAsync(ev.MeetUrl, ev.Title, ev.End, leaveAfter, ev.Private);
        }
        else await o.StartAsync(req.Code, leaveAfter is null ? "Ad-hoc meeting" : "Test meeting", null, leaveAfter);
        return Results.Ok(new { state = o.State.ToString() });
    }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
});
app.MapPost("/api/meeting/end", async (RoomOrchestrator o) => { await o.EndAsync(); return Results.Ok(); });
app.MapPost("/api/meeting/mic/toggle", async (RoomOrchestrator o) => Results.Ok(new { muted = await o.ToggleMicAsync() }));
app.MapPost("/api/meeting/volume", async (VolumeRequest req, AudioService a) =>
{
    try { return Results.Ok(new { volume = await a.SetVolumeAsync(req.Percent) }); }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message); }
});

// ---------- Admin ----------
var admin = app.MapGroup("/api/admin");
admin.MapGet("/config", () => store.GetMasked());
admin.MapPut("/config", (RoomConfig cfg) =>
{
    if (cfg.Normalize().Validate() is { } error) return Results.BadRequest(new { error });
    store.Save(cfg);
    return Results.Ok();
});

admin.MapPost("/apply", async (string? part, AudioService a, VideoPipelineService v, ChromeManager c, RoomOrchestrator o) =>
{
    await o.EndAsync();
    if (part is null or "audio") await a.ApplyAsync();
    if (part is null or "video") await v.RestartAsync();
    if (part is null or "browsers") await c.RestartAllAsync();
    return Results.Ok();
});

admin.MapPost("/screens/{role}/login", async (ScreenRole role, bool enable, ChromeManager c, RoomOrchestrator o) =>
{
    try
    {
        await o.EndAsync();
        await c.SetLoginModeAsync(role, enable);
        return Results.Ok();
    }
    catch (ArgumentException ex) { return Results.NotFound(new { error = ex.Message }); }
});
admin.MapPost("/screens/identify", async (ChromeManager c) => { await c.IdentifyAsync(); return Results.Ok(); });

admin.MapGet("/cameras/{id}/snapshot", async (string id) =>
{
    if (store.Current.Cameras.FirstOrDefault(c => c.Id == id) is not { } cam) return Results.NotFound();
    var img = await VideoPipelineService.SnapshotAsync(cam);
    return img is null ? Results.Problem("No image. Check address, port, path and credentials.") : Results.File(img, "image/jpeg");
});

admin.MapGet("/devices", async (XDisplay x) => new
{
    audioSources = await AudioService.ListSourcesAsync(),
    audioSinks = await AudioService.ListSinksAsync(),
    videoDevices = DeviceProbe.VideoDevices(),
    monitors = await DeviceProbe.MonitorsAsync(x, store.Current.XDisplay),
    chromePath = ChromeManager.ResolveChromePath(store.Current.ChromePath)
});
admin.MapGet("/audio/level", async () => new { peakDb = await AudioService.MeasurePeakAsync() });
admin.MapPost("/audio/test-tone", async () =>
    await AudioService.PlayTestToneAsync() ? Results.Ok() : Results.Problem("The test tone could not be played. Check the speaker selection."));

admin.MapGet("/selectors", (MeetAutomation m) => Results.Text(m.ReadSelectors(), "application/json"));
admin.MapPut("/selectors", async (HttpRequest req, MeetAutomation m) =>
{
    using var reader = new StreamReader(req.Body);
    var body = await reader.ReadToEndAsync();
    if (MeetAutomation.ValidateSelectors(body) is { } error) return Results.BadRequest(new { error });
    m.SaveSelectors(body);
    return Results.Ok();
});

// Panels (room tablet / door sign): the token is created here, the device opens /touch/?token=… or /info/?token=…
admin.MapGet("/panels", () => store.Current.Panels.Select(p => new { p.Id, lastSeen = panelTracker.LastSeen(p.Id) }));
admin.MapPost("/panels", (PanelRequest req) =>
{
    var panel = new PanelDevice
    {
        Name = string.IsNullOrWhiteSpace(req.Name) ? (req.Kind == PanelKind.Info ? "Door sign" : "Room tablet") : req.Name.Trim(),
        Kind = req.Kind,
        Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=')
    };
    store.Update(c => c.Panels.Add(panel));
    return Results.Ok(new { panel });
});
admin.MapDelete("/panels/{id}", (string id) =>
{
    store.Update(c => c.Panels.RemoveAll(p => p.Id == id));
    return Results.Ok();
});

admin.MapGet("/logs", (LogBuffer b) => b.Snapshot());
admin.MapPost("/calendar/test", async (GoogleCalendarService cal) =>
{
    var ev = await cal.GetTodayAsync(force: true);
    return Results.Ok(new { count = ev.Count, error = store.Current.Calendar.Enabled ? cal.LastError : "The calendar is turned off" });
});

app.Run();

public sealed record StartRequest(string? EventId, string? Code, int? LeaveAfterSeconds);
public sealed record PanelRequest(string? Name, PanelKind Kind);
public sealed record VolumeRequest(int Percent);
public partial class Program;
