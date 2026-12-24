using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GRoom.Config;
using GRoom.Infrastructure;
using GRoom.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace GRoom.Tests;

public sealed class AppFixture : WebApplicationFactory<Program>
{
    private readonly TempDir _dir = new();
    public AppFixture()
    {
        Environment.SetEnvironmentVariable("GROOM_DATA", _dir.Path);
        Environment.SetEnvironmentVariable("GROOM_ADMIN_PASSWORD", "test-pw");
    }
    // No ffmpeg, pactl or Chrome while testing the HTTP surface
    protected override void ConfigureWebHost(IWebHostBuilder b) => b.ConfigureServices(s => s.RemoveAll<IHostedService>());
    protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) _dir.Dispose(); }

    public HttpClient Anonymous() => CreateClient(new() { AllowAutoRedirect = false });
    public HttpClient Admin()
    {
        var c = Anonymous();
        c.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:test-pw")));
        return c;
    }
}

public class ApiTests(AppFixture app) : IClassFixture<AppFixture>
{
    [Theory]
    [InlineData("/admin/", AccessLevel.Admin)]
    [InlineData("/ADMIN/", AccessLevel.Admin)]
    [InlineData("/API/Admin/config", AccessLevel.Admin)]
    [InlineData("/api/something-new", AccessLevel.Admin)]
    [InlineData("/api/meeting/start", AccessLevel.Control)]
    [InlineData("/api/status", AccessLevel.Control)]
    [InlineData("/api/calendar/today", AccessLevel.Control)]
    [InlineData("/api/room/info", AccessLevel.Read)]
    [InlineData("/api/Room/Present", AccessLevel.Local)]
    [InlineData("/touch/", AccessLevel.Public)]
    public void Paths_are_classified(string path, AccessLevel level) => Assert.Equal(level, AccessPolicy.Classify(path));

    [Fact]
    public void Proxied_requests_are_not_local()
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.True(AccessPolicy.IsLocal(ctx));
        ctx.Request.Headers["X-Forwarded-For"] = "10.0.0.9";
        Assert.False(AccessPolicy.IsLocal(ctx));
    }

    [Theory]
    [InlineData("/api/admin/config")]
    [InlineData("/API/ADMIN/CONFIG")]
    [InlineData("/admin/")]
    [InlineData("/api/status")]
    [InlineData("/api/room/info")]
    public async Task Anonymous_remote_requests_are_rejected(string path) =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.Anonymous().GetAsync(path)).StatusCode);

    [Theory]
    [InlineData("/admin/")]
    [InlineData("/touch/")]
    [InlineData("/info/")]
    [InlineData("/idle/")]
    [InlineData("/api/admin/selectors")]
    [InlineData("/api/status")]
    [InlineData("/api/calendar/today")]
    [InlineData("/api/room/present")]
    public async Task Pages_and_endpoints_answer(string path) =>
        Assert.Equal(HttpStatusCode.OK, (await app.Admin().GetAsync(path)).StatusCode);

    [Fact]
    public async Task Panels_get_exactly_their_rights_and_can_be_revoked()
    {
        var admin = app.Admin();
        async Task<(string Id, HttpClient Client)> Pair(string kind)
        {
            var res = await (await admin.PostAsJsonAsync("/api/admin/panels", new { kind })).Content.ReadFromJsonAsync<JsonElement>();
            var c = app.Anonymous();
            c.DefaultRequestHeaders.Add("X-Room-Token", res.GetProperty("panel").GetProperty("token").GetString());
            return (res.GetProperty("panel").GetProperty("id").GetString()!, c);
        }
        async Task<HttpStatusCode> Get(HttpClient c, string p) => (await c.GetAsync(p)).StatusCode;

        var (touchId, touch) = await Pair("Touch");
        var (_, info) = await Pair("Info");
        Assert.Equal(HttpStatusCode.OK, await Get(touch, "/api/status"));
        Assert.Equal(HttpStatusCode.OK, await Get(info, "/api/room/info"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(info, "/api/status"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(info, "/api/calendar/today"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await info.PostAsync("/api/meeting/end", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(touch, "/api/room/present"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(touch, "/api/admin/config"));

        await admin.DeleteAsync($"/api/admin/panels/{touchId}");
        var revoked = await touch.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.Empty(revoked.Headers.WwwAuthenticate); // no login dialog on the tablet
    }

    [Fact]
    public async Task Config_is_validated_and_masked()
    {
        var admin = app.Admin();
        var cfg = JsonSerializer.Deserialize<RoomConfig>(await admin.GetStringAsync("/api/admin/config"), ConfigStore.Json)!;
        cfg.Cameras[0].Password = "hunter2";
        Assert.True((await admin.PutAsJsonAsync("/api/admin/config", cfg, ConfigStore.Json)).IsSuccessStatusCode);
        Assert.DoesNotContain("hunter2", await admin.GetStringAsync("/api/admin/config"));
        cfg.Screens[1].Role = cfg.Screens[0].Role;
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/config", cfg, ConfigStore.Json)).StatusCode);
    }

    [Fact]
    public async Task Cross_site_posts_are_refused()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/meeting/end");
        req.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.Forbidden, (await app.Admin().SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Invalid_meeting_code_is_a_bad_request() =>
        Assert.Equal(HttpStatusCode.BadRequest, (await app.Admin().PostAsJsonAsync("/api/meeting/start", new { code = "https://evil.example" })).StatusCode);

    [Theory]
    [InlineData(false, "abc-defg-hij")]
    [InlineData(true, null)]
    public async Task Code_of_a_private_meeting_is_not_displayed(bool isPrivate, string? expected)
    {
        // The join never finishes: this is the moment the presentation display is still idle
        await using var host = app.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IMeetAutomation>(new PendingMeet())));
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = app.Admin().DefaultRequestHeaders.Authorization;
        var room = host.Services.GetRequiredService<RoomOrchestrator>();
        await room.StartAsync("abc-defg-hij", "Talk", null, null, isPrivate);
        var res = await client.GetFromJsonAsync<JsonElement>("/api/room/present");
        Assert.Equal(expected, res.GetProperty("code").GetString());
        Assert.Equal(isPrivate ? null : "Talk", res.GetProperty("title").GetString());
        await room.EndAsync();
    }

    private sealed class PendingMeet : IMeetAutomation
    {
        public Task JoinAsync(JoinOptions o, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);
        public Task<MeetState> GetStateAsync(ScreenRole role, CancellationToken ct) => Task.FromResult(new MeetState(false, false, false, false, null));
        public Task SetMicAsync(ScreenRole role, bool on, CancellationToken ct) => Task.CompletedTask;
        public Task LeaveAsync(ScreenRole role, CancellationToken ct) => Task.CompletedTask;
    }
}
