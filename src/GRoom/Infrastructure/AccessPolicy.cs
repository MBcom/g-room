using System.Net;
using System.Security.Cryptography;
using System.Text;
using GRoom.Config;

namespace GRoom.Infrastructure;

public enum AccessLevel { Public, Read, Control, Local, Admin }

/// <summary>
/// Who may call what:
///   Admin   – /admin and /api/admin: basic auth
///   Local   – data that must not leave the room PC (Meet code): loopback or admin
///   Control – meeting, status, calendar: loopback, admin or a touch panel
///   Read    – /api/room/info: additionally info panels. Door signs hang outside the room, so they only get
///             this endpoint, which honours the "show titles/organizer" settings.
/// </summary>
public sealed class AccessPolicy(string adminUser, string adminPassword, ConfigStore store, PanelTracker panels)
{
    /// <summary>Case-insensitive like ASP.NET routing; otherwise "/API/admin" would bypass the check.</summary>
    public static AccessLevel Classify(PathString path)
    {
        if (path.StartsWithSegments("/admin") || path.StartsWithSegments("/api/admin")) return AccessLevel.Admin;
        if (path.StartsWithSegments("/api/meeting") || path.StartsWithSegments("/api/status") || path.StartsWithSegments("/api/calendar")) return AccessLevel.Control;
        if (path.StartsWithSegments("/api/room/present")) return AccessLevel.Local;
        if (path.StartsWithSegments("/api/room")) return AccessLevel.Read;
        // Anything new under /api is locked down until it is classified here
        return path.StartsWithSegments("/api") ? AccessLevel.Admin : AccessLevel.Public;
    }

    public bool IsAllowed(HttpContext ctx)
    {
        var level = Classify(ctx.Request.Path);
        if (level == AccessLevel.Public) return true;
        if (IsAdmin(ctx.Request.Headers.Authorization)) return true;
        if (level == AccessLevel.Admin) return false;
        if (IsLocal(ctx)) return true;
        if (level == AccessLevel.Local) return false;
        var panel = PanelFor(TokenOf(ctx));
        if (panel is null) return false;
        panels.Seen(panel.Id);
        return level == AccessLevel.Read || panel.Kind == PanelKind.Touch;
    }

    public static string TokenOf(HttpContext ctx)
    {
        var tok = ctx.Request.Headers["X-Room-Token"].ToString();
        return tok.Length > 0 ? tok : ctx.Request.Query["token"].ToString();
    }

    internal bool IsAdmin(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[6..].Trim()));
            var idx = raw.IndexOf(':');
            return idx >= 0 && (Same(raw[..idx], adminUser) & Same(raw[(idx + 1)..], adminPassword));
        }
        catch (FormatException) { return false; }
    }

    internal PanelDevice? PanelFor(string token) => token.Length < 16
        ? null
        : store.Current.Panels.FirstOrDefault(p => p.Enabled && Same(p.Token, token));

    /// <summary>Loopback without a proxy in front. Behind a local reverse proxy every client would look like the kiosk.</summary>
    internal static bool IsLocal(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)
        && !ctx.Request.Headers.ContainsKey("X-Forwarded-For") && !ctx.Request.Headers.ContainsKey("Forwarded");

    private static bool Same(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}

/// <summary>Remembers when each paired device last called in (in memory only).</summary>
public sealed class PanelTracker
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _seen = new();
    public void Seen(string id) => _seen[id] = DateTimeOffset.Now;
    public DateTimeOffset? LastSeen(string id) => _seen.TryGetValue(id, out var t) ? t : null;
}
