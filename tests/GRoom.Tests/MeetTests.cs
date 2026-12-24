using GRoom.Infrastructure;
using GRoom.Services;

namespace GRoom.Tests;

public class MeetTests
{
    private const string Url = "https://meet.google.com/abc-defg-hij";

    [Theory]
    [InlineData("abc-defg-hij", Url)]
    [InlineData("  ABC-DEFG-HIJ ", Url)]
    [InlineData("abcdefghij", Url)]
    [InlineData("meet.google.com/abc-defg-hij", Url)]
    [InlineData("https://meet.google.com/abc-defg-hij?authuser=1&hl=de", Url)]
    [InlineData("https://meet.google.com/lookup/AbC123_x", "https://meet.google.com/lookup/AbC123_x")]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("abc-defg-hi", null)]
    [InlineData("abc-defg-hi1", null)]
    [InlineData("http://meet.google.com/abc-defg-hij", null)]
    [InlineData("https://evil.example/abc-defg-hij", null)]
    [InlineData("https://meet.google.com.evil.example/abc-defg-hij", null)]
    [InlineData("https://meet.google.com@evil.example/abc-defg-hij", null)]
    [InlineData("https://meet.google.com/lookup/../settings", null)]
    [InlineData("https://meet.google.com/settings", null)]
    [InlineData("javascript:alert(1)", null)]
    public void Only_real_meet_links_are_accepted(string? input, string? expected) =>
        Assert.Equal(expected, MeetAutomation.NormalizeMeetUrl(input));

    [Fact]
    public void Code_of_link()
    {
        Assert.Equal("abc-defg-hij", MeetAutomation.CodeOf(Url));
        Assert.Null(MeetAutomation.CodeOf("https://meet.google.com/lookup/abcdefghij"));
        Assert.Null(MeetAutomation.CodeOf(null));
    }

    [Fact]
    public void Shipped_selectors_are_valid() =>
        Assert.Null(MeetAutomation.ValidateSelectors(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "meet-selectors.json"))));

    [Theory]
    [InlineData("[]")]
    [InlineData("nope")]
    [InlineData("""{ "join": ["a"] }""")]
    [InlineData("""{ "join": ["("], "leave": ["a"], "micTurnOff": ["a"], "micTurnOn": ["a"], "camTurnOff": ["a"], "camTurnOn": ["a"] }""")]
    [InlineData("""{ "join": [1], "leave": ["a"], "micTurnOff": ["a"], "micTurnOn": ["a"], "camTurnOff": ["a"], "camTurnOn": ["a"] }""")]
    public void Broken_selectors_are_rejected(string json) => Assert.NotNull(MeetAutomation.ValidateSelectors(json));
}

public class ParserTests
{
    [Fact]
    public void Chrome_path_prefers_configured_then_known_locations()
    {
        Assert.Equal("/opt/chrome", ChromeManager.ResolveChromePath("/opt/chrome", p => true));
        Assert.Equal("/usr/bin/google-chrome", ChromeManager.ResolveChromePath("", p => true));
        Assert.Equal("/usr/bin/chromium", ChromeManager.ResolveChromePath("/usr/bin/google-chrome", p => p == "/usr/bin/chromium"));
        Assert.Equal("/usr/bin/chromium-browser", ChromeManager.ResolveChromePath(null, p => p == "/usr/bin/chromium-browser"));
        Assert.Equal("/opt/chrome", ChromeManager.ResolveChromePath("/opt/chrome", p => false));
    }

    [Fact]
    public void Monitors()
    {
        var m = DeviceProbe.ParseMonitors("Monitors: 2\n 0: +*HDMI-1 1920/527x1080/296+0+0  HDMI-1\n 1: +DP-1 3840/600x2160/340+1920+0  DP-1\n");
        Assert.Equal(new[] { new MonitorInfo("HDMI-1", 1920, 1080, 0, 0), new MonitorInfo("DP-1", 3840, 2160, 1920, 0) }, m);
    }

    [Fact]
    public void Credentials_are_removed_from_ffmpeg_output()
    {
        Assert.Equal("[in#0] Error opening input rtsp://***@10.0.0.5:554/s: 401", ProcessRunner.Redact("[in#0] Error opening input rtsp://admin:p%40ss@10.0.0.5:554/s: 401"));
        Assert.DoesNotContain("ss", ProcessRunner.Redact("rtsp://admin:p@ss/x@10.0.0.5/s").Split('/')[2]);
        Assert.Equal("rtsp://10.0.0.5/s: timeout", ProcessRunner.Redact("rtsp://10.0.0.5/s: timeout"));
    }

    [Fact]
    public void Audio_output_parsing()
    {
        Assert.Equal(60, AudioService.ParseVolume("Volume: front-left: 39322 /  60% / -13.31 dB,   front-right: 39322 /  60% / -13.31 dB"));
        Assert.Equal(100, AudioService.ParseVolume("Volume: mono: 98304 / 150% / 10.57 dB"));
        Assert.Null(AudioService.ParseVolume("Connection refused"));
        Assert.Equal(-17.3, AudioService.ParsePeak("[Parsed_volumedetect_0 @ 0x1] max_volume: -17.3 dB"));
        Assert.Null(AudioService.ParsePeak("no such device"));
        Assert.True(AudioService.OwnModule("12\tmodule-null-sink\tsink_name=groom_mix rate=48000"));
        Assert.False(AudioService.OwnModule("13\tmodule-null-sink\tsink_name=bridegroom"));
    }
}
