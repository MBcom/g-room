using System.Text.RegularExpressions;

namespace GRoom.Config;

/// <summary>
/// Process-level settings. Everything a room admin changes lives in config.json (see <see cref="RoomConfig"/>).
/// Lookup order per value: GROOM_* environment, legacy MEETROOM_* environment, env file (/etc/g-room/g-room.env), appsettings.json.
/// </summary>
public sealed partial record AppEnvironment(string DataDir, string ConfigFile, string AdminUser, string? AdminPassword, string Urls)
{
    public const string DefaultDataDir = "/var/lib/g-room";
    public const string DefaultUrls = "http://0.0.0.0:5080";
    public const string DefaultEnvFile = "/etc/g-room/g-room.env";

    public static AppEnvironment Resolve(Func<string, string?> env, IReadOnlyDictionary<string, string> envFile, IConfiguration conf, string? commandLineUrls = null)
    {
        string? Get(string name) =>
            NonEmpty(env("GROOM_" + name)) ?? NonEmpty(env("MEETROOM_" + name)) ??
            NonEmpty(envFile.GetValueOrDefault("GROOM_" + name)) ?? NonEmpty(envFile.GetValueOrDefault("MEETROOM_" + name));

        var section = conf.GetSection("GRoom");
        var dataDir = Get("DATA") ?? NonEmpty(section["DataDir"]) ?? DefaultDataDir;
        return new AppEnvironment(
            dataDir,
            Get("CONFIG_FILE") ?? Path.Combine(dataDir, "config.json"),
            NonEmpty(section["AdminUser"]) ?? "admin",
            Get("ADMIN_PASSWORD") ?? NonEmpty(section["AdminPassword"]),
            NonEmpty(commandLineUrls) ?? Get("URLS") ?? NonEmpty(env("ASPNETCORE_URLS")) ?? NonEmpty(conf["urls"]) ?? DefaultUrls);
    }

    /// <summary>Port the local kiosk browsers use to reach this process.</summary>
    public int LocalPort => PortOf(Urls);

    internal static int PortOf(string urls)
    {
        var first = urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
        if (first is null) return 5080;
        var m = PortPattern().Match(first);
        return m.Success && int.TryParse(m.Groups[1].Value, out var p) ? p : 80;
    }

    /// <summary>Reads a systemd-style EnvironmentFile. Missing or unreadable files yield an empty set.</summary>
    public static IReadOnlyDictionary<string, string> ReadEnvFile(string path)
    {
        try { return File.Exists(path) ? ParseEnvFile(File.ReadAllText(path)) : new Dictionary<string, string>(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new Dictionary<string, string>(); }
    }

    internal static Dictionary<string, string> ParseEnvFile(string text)
    {
        var result = new Dictionary<string, string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0 || line[0] is '#' or ';') continue;
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && (value[0] is '"' or '\'') && value[^1] == value[0]) value = value[1..^1];
            result[line[..eq].Trim()] = value;
        }
        return result;
    }

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    [GeneratedRegex(@":(\d+)/?$")]
    private static partial Regex PortPattern();
}
