using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GRoom.Config;
using GRoom.Services;

namespace GRoom.Tests;

public class CalendarTests
{
    private const string Json = """
    { "items": [
      { "id": "a", "summary": "Weekly", "hangoutLink": "https://meet.google.com/abc-defg-hij",
        "start": { "dateTime": "2026-01-12T10:00:00+01:00" }, "end": { "dateTime": "2026-01-12T11:00:00+01:00" },
        "organizer": { "email": "o@example.com", "displayName": "Olive" } },
      { "id": "b", "summary": "Salary talk", "visibility": "private",
        "start": { "dateTime": "2026-01-12T12:00:00Z" }, "end": { "dateTime": "2026-01-12T13:00:00Z" },
        "organizer": { "email": "boss@example.com" } },
      { "id": "c", "status": "cancelled" },
      { "id": "d", "summary": "Declined", "start": { "dateTime": "2026-01-12T12:00:00Z" }, "end": { "dateTime": "2026-01-12T13:00:00Z" },
        "attendees": [ { "resource": true, "self": true, "responseStatus": "declined" } ] },
      { "id": "e", "start": { "dateTime": "2026-01-12T14:00:00Z" }, "end": { "dateTime": "2026-01-12T15:00:00Z" },
        "attendees": [ { "resource": true, "responseStatus": "declined" }, { "resource": true, "self": true, "responseStatus": "accepted" } ],
        "conferenceData": { "entryPoints": [ { "entryPointType": "phone", "uri": "tel:1" }, { "entryPointType": "video", "uri": "https://meet.google.com/xyz-abcd-efg" } ] } },
      { "id": "f", "summary": "Holiday", "start": { "date": "2026-01-12" }, "end": { "date": "2026-01-13" } }
    ] }
    """;

    private static readonly List<RoomEvent> Events = GoogleCalendarService.Parse(Json);
    private static RoomEvent Get(string id) => Events.Single(e => e.Id == id);

    [Fact]
    public void Maps_events()
    {
        Assert.Equal(new[] { "a", "b", "e", "f" }, Events.Select(e => e.Id));
        Assert.Equal(("Weekly", "Olive", "https://meet.google.com/abc-defg-hij"), (Get("a").Title, Get("a").Organizer, Get("a").MeetUrl));
        Assert.Equal(new DateTimeOffset(2026, 1, 12, 9, 0, 0, TimeSpan.Zero), Get("a").Start);
        Assert.Equal("(no title)", Get("e").Title);
        Assert.Equal("https://meet.google.com/xyz-abcd-efg", Get("e").MeetUrl);
        Assert.True(Get("f").AllDay);
        Assert.Empty(GoogleCalendarService.Parse("{}"));
    }

    [Fact]
    public void Private_events_are_anonymous_from_the_start()
    {
        Assert.True(Get("b").Private);
        Assert.Equal("Private meeting", Get("b").Title);
        Assert.Null(Get("b").Organizer);
    }

    // Local times, because the views group by local day
    private static DateTimeOffset At(int h, int m = 0, int day = 12) => new(new DateTime(2026, 1, day, h, m, 0, DateTimeKind.Local));
    private static RoomEvent Ev(string id, DateTimeOffset s, DateTimeOffset e, bool priv = false) => new(id, "T-" + id, s, e, false, "https://meet.google.com/abc-defg-hij", "Org", priv);
    private static RoomInfo Info(DateTimeOffset now, InfoSettings? s = null, bool inCall = false, params RoomEvent[] ev) =>
        RoomViews.BuildInfo(new RoomConfig { Info = s ?? new() }, ev, now, 3, inCall, false);

    [Fact]
    public void Touch_view_opens_the_start_window_before_the_meeting()
    {
        var e = Ev("x", At(10), At(11));
        Assert.False(RoomViews.ToTouch(e, At(9, 49), 10).Joinable);
        Assert.True(RoomViews.ToTouch(e, At(9, 50), 10).Joinable);
        Assert.True(RoomViews.ToTouch(e, At(10, 30), 10) is { Joinable: true, Current: true, Past: false });
        Assert.True(RoomViews.ToTouch(e, At(11), 10) is { Joinable: false, Current: false, Past: true });
        Assert.DoesNotContain("meet.google.com", JsonSerializer.Serialize(RoomViews.ToTouch(e, At(10), 10)));
    }

    [Fact]
    public void Door_sign_hides_what_it_should()
    {
        var hidden = new InfoSettings { ShowTitles = false, ShowOrganizer = false };
        var i = Info(At(10), hidden, false, Ev("x", At(9), At(11)));
        Assert.Null(i.Current!.Title);
        Assert.Null(i.Current.Organizer);
        var p = Info(At(10), null, false, Ev("x", At(9), At(11), priv: true));
        Assert.Equal(("Private meeting", null), (p.Current!.Title, p.Current.Organizer));
        Assert.DoesNotContain("meet.google.com", JsonSerializer.Serialize(p));
    }

    [Fact]
    public void Door_sign_status()
    {
        var a = Ev("a", At(10), At(10, 30));
        var b = Ev("b", At(10, 30), At(11, 30));
        var c = Ev("c", At(14), At(15));
        var busy = Info(At(10, 12), null, false, a, b, c);
        Assert.Equal(("busy", At(11, 30)), (busy.Status, busy.BusyUntil!.Value));
        Assert.Equal("T-b", busy.Next!.Title);
        Assert.Equal(("soon", At(10)), (Info(At(9, 45), null, false, a).Status, Info(At(9, 45), null, false, a).FreeUntil!.Value));
        Assert.Equal("free", Info(At(9, 44), null, false, a).Status);
        Assert.Equal("busy", Info(At(8), null, inCall: true, a).Status);
    }

    [Fact]
    public void Free_until_only_counts_today()
    {
        var i = Info(At(16), null, false, Ev("t", At(9, 0, 13), At(10, 0, 13)));
        Assert.Null(i.FreeUntil);
        Assert.Equal("T-t", i.Next!.Title);
        Assert.Equal(new[] { 0, 1, 0 }, i.Days.Select(d => d.Events.Count));
        Assert.Equal("2026-01-12", i.Days[0].Date);
    }
}

public class JwtTests
{
    private static byte[] Decode(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));

    [Theory]
    [InlineData("room@example.com")]
    [InlineData("")]
    public void Assertion_has_the_shape_google_expects(string user)
    {
        using var rsa = RSA.Create(2048);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var jwt = GoogleJwt.Create("sa@example.iam.gserviceaccount.com", "https://oauth2.example/token", "scope", user, rsa.ExportPkcs8PrivateKeyPem(), now);

        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        Assert.DoesNotMatch("[+/=]", jwt);
        Assert.Equal("""{"alg":"RS256","typ":"JWT"}""", Encoding.UTF8.GetString(Decode(parts[0])));

        var claims = JsonDocument.Parse(Decode(parts[1])).RootElement;
        Assert.Equal("sa@example.iam.gserviceaccount.com", claims.GetProperty("iss").GetString());
        Assert.Equal("https://oauth2.example/token", claims.GetProperty("aud").GetString());
        Assert.Equal(3600, claims.GetProperty("exp").GetInt64() - claims.GetProperty("iat").GetInt64());
        Assert.Equal(user != "", claims.TryGetProperty("sub", out _));
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}
