using System.Text.RegularExpressions;

namespace GRoom.Infrastructure;

public sealed record MonitorInfo(string Name, int Width, int Height, int X, int Y);
public sealed record VideoDevice(string Device, string Name);

/// <summary>Hardware discovery for the admin portal.</summary>
public static partial class DeviceProbe
{
    public static async Task<List<MonitorInfo>> MonitorsAsync(XDisplay xDisplay, string configuredDisplay)
    {
        if (await xDisplay.FindAsync(configuredDisplay) is not { } display) return new();
        var (code, output) = await ProcessRunner.ExecAsync("xrandr", new[] { "--listmonitors" }, env: new Dictionary<string, string> { ["DISPLAY"] = display });
        return code == 0 ? ParseMonitors(output) : new();
    }

    /// <summary>" 0: +*HDMI-1 1920/527x1080/296+0+0  HDMI-1"</summary>
    internal static List<MonitorInfo> ParseMonitors(string xrandr) => MonitorLine().Matches(xrandr).Select(m =>
        new MonitorInfo(m.Groups[5].Value, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value))).ToList();

    public static List<VideoDevice> VideoDevices()
    {
        const string root = "/sys/class/video4linux";
        if (!Directory.Exists(root)) return new();
        return Directory.GetDirectories(root).Select(d =>
        {
            var name = Path.Combine(d, "name");
            return new VideoDevice("/dev/" + Path.GetFileName(d), File.Exists(name) ? File.ReadAllText(name).Trim() : "");
        }).OrderBy(d => d.Device.Length).ThenBy(d => d.Device, StringComparer.Ordinal).ToList();
    }

    [GeneratedRegex(@"^\s*\d+:\s+\S+\s+(\d+)/\d+x(\d+)/\d+\+(\d+)\+(\d+)\s+(\S+)", RegexOptions.Multiline)]
    private static partial Regex MonitorLine();
}
