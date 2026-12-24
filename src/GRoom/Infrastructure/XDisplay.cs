using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace GRoom.Infrastructure;

/// <summary>
/// Tells whether an X server is there before something that needs one (Chrome, xrandr) is started.
/// Until the kiosk session runs there is none, and Chrome would crash on every start.
/// </summary>
public sealed partial class XDisplay(ILogger<XDisplay> log)
{
    private readonly object _lock = new();
    private string? _waitingFor;

    // Replaced in tests
    internal Func<string, Task<bool>> Probe { get; init; } = IsAvailableAsync;
    internal Func<string?> SessionDisplay { get; init; } = () => Environment.GetEnvironmentVariable("DISPLAY");
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>
    /// The configured display, or else the one the kiosk session handed to us
    /// (xinitrc: systemctl --user import-environment DISPLAY). Null if neither has an X server.
    /// </summary>
    public async Task<string?> FindAsync(string? configured)
    {
        foreach (var display in new[] { NameOf(configured), SessionDisplay() }.Distinct())
            if (!string.IsNullOrWhiteSpace(display) && await Probe(display)) return display;
        return null;
    }

    /// <summary>Waits for an X server. All waiting browsers together cause one log line, not one per attempt.</summary>
    public async Task<string> WaitAsync(string? configured, Action? onWaiting, CancellationToken ct)
    {
        var backoff = new Backoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await FindAsync(configured) is { } display)
            {
                lock (_lock)
                {
                    if (_waitingFor != null) log.LogInformation("X display {Display} is available", display);
                    _waitingFor = null;
                }
                return display;
            }
            var name = NameOf(configured);
            lock (_lock)
            {
                if (_waitingFor != name) log.LogWarning("Waiting for X display {Display}. Is the kiosk session running (g-room-setup-kiosk enable)?", name);
                _waitingFor = name;
            }
            onWaiting?.Invoke();
            await Delay(backoff.Next(), ct);
        }
    }

    public static string NameOf(string? configured) => string.IsNullOrWhiteSpace(configured) ? ":0" : configured.Trim();

    /// <summary>
    /// Connects to the socket of the X server; the file alone may be left over from a crashed one.
    /// Displays on other hosts cannot be checked this way and count as available.
    /// </summary>
    internal static async Task<bool> IsAvailableAsync(string display)
    {
        if (Parse(display) is not { } d) return false;
        if (!d.Local) return true;
        var path = $"/tmp/.X11-unix/X{d.Number}";
        return await CanConnectAsync(path) || await CanConnectAsync("\0" + path); // "\0": abstract socket
    }

    /// <summary>"[host]:number[.screen]", or null if it is not a display name.</summary>
    internal static (bool Local, int Number)? Parse(string display) =>
        DisplayName().Match(display.Trim()) is { Success: true } m && int.TryParse(m.Groups[2].Value, out var n)
            ? (m.Groups[1].Value is "" or "unix", n) : null;

    internal static async Task<bool> CanConnectAsync(string socketPath)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeout.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return false; }
    }

    [GeneratedRegex(@"^([^:/\s]*):(\d+)(?:\.\d+)?$")]
    private static partial Regex DisplayName();
}
