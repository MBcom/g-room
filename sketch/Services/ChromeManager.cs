using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using MeetRoom.Config;
using MeetRoom.Infrastructure;

namespace MeetRoom.Services;

public sealed record BrowserStatus(ScreenRole Role, string State, int? Pid, int Restarts, bool LoginMode);

/// <summary>
/// Startet je Bildschirm eine eigene Chrome-Instanz (eigenes Profil, eigener Debug-Port, Kiosk auf Monitor-Position)
/// und hält sie am Leben. Steuerung läuft danach über CDP.
/// </summary>
public sealed class ChromeManager(ConfigStore store, ILogger<ChromeManager> log, IConfiguration conf) : BackgroundService
{
    private sealed class Slot
    {
        public required ScreenConfig Screen;
        public CancellationTokenSource Cts = new();
        public Task? Loop;
        public Process? Proc;
        public int Restarts;
        public bool LoginMode;
        public string State = "starting";
        public CdpClient? Cdp;
        public readonly SemaphoreSlim CdpLock = new(1, 1);
    }

    private readonly ConcurrentDictionary<ScreenRole, Slot> _slots = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationToken _stopping;
    private int LocalPort => int.TryParse(Regex.Match(conf["Urls"] ?? "", @":(\d+)").Groups[1].Value, out var p) ? p : 5080;

    public string ProfileRoot => Path.Combine(store.DataDir, "profiles");
    public string IdleUrl(ScreenRole r) => r switch
    {
        ScreenRole.Calendar => $"http://127.0.0.1:{LocalPort}/touch/",
        ScreenRole.Info => $"http://127.0.0.1:{LocalPort}/info/",
        _ => $"http://127.0.0.1:{LocalPort}/idle/?role={r}"
    };

    public IReadOnlyCollection<BrowserStatus> Status =>
        _slots.Values.Select(s => new BrowserStatus(s.Screen.Role, s.State, s.Proc is { HasExited: false } ? s.Proc.Id : null, s.Restarts, s.LoginMode)).ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await Task.Delay(2500, stoppingToken); // Audio + Video zuerst hochfahren lassen
        await RestartAllAsync();
        try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { }
        foreach (var s in _slots.Values) await StopSlotAsync(s);
    }

    public async Task RestartAllAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var s in _slots.Values) await StopSlotAsync(s);
            _slots.Clear();
            foreach (var screen in store.Current.Screens)
                StartSlot(new Slot { Screen = screen });
        }
        finally { _gate.Release(); }
    }

    /// <summary>Startet die Instanz ohne Kiosk auf accounts.google.com, damit das Raumkonto einmalig angemeldet werden kann.</summary>
    public Task SetLoginModeAsync(ScreenRole role, bool login) => RestartSlotAsync(role, login);

    private async Task RestartSlotAsync(ScreenRole role, bool login)
    {
        await _gate.WaitAsync();
        try
        {
            if (_slots.TryRemove(role, out var old)) await StopSlotAsync(old);
            var screen = store.Current.Screens.First(s => s.Role == role);
            StartSlot(new Slot { Screen = screen, LoginMode = login });
        }
        finally { _gate.Release(); }
    }

    private void StartSlot(Slot s)
    {
        s.Cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        _slots[s.Screen.Role] = s;
        s.Loop = Task.Run(() => RunLoopAsync(s, s.Cts.Token));
    }

    private static async Task StopSlotAsync(Slot s)
    {
        s.Cts.Cancel();
        if (s.Cdp != null) await s.Cdp.DisposeAsync();
        if (s.Loop != null) try { await s.Loop; } catch { }
    }

    private async Task RunLoopAsync(Slot s, CancellationToken ct)
    {
        var cfg = store.Current;
        var profile = Path.Combine(ProfileRoot, s.Screen.Role.ToString().ToLowerInvariant());
        Directory.CreateDirectory(profile);

        while (!ct.IsCancellationRequested)
        {
            SanitizeProfile(profile);
            var psi = new ProcessStartInfo(cfg.ChromePath);
            psi.Environment["DISPLAY"] = cfg.XDisplay;
            foreach (var a in BuildArgs(s, cfg, profile)) psi.ArgumentList.Add(a);

            var started = DateTime.UtcNow;
            s.State = "running";
            log.LogInformation("Starte Chrome für {Role} (Port {Port}{Login})", s.Screen.Role, s.Screen.DebugPort, s.LoginMode ? ", Login-Modus" : "");
            try
            {
                var code = await ProcessRunner.RunAsync(psi, l => { if (l.Contains("ERROR")) log.LogDebug("[chrome {R}] {L}", s.Screen.Role, l); }, ct, p => s.Proc = p);
                if (ct.IsCancellationRequested) break;
                log.LogWarning("Chrome {Role} beendet (Exit {Code}) – Neustart", s.Screen.Role, code);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "Chrome {Role} konnte nicht gestartet werden", s.Screen.Role);
            }

            s.State = "restarting";
            s.Restarts++;
            if (s.Cdp != null) { await s.Cdp.DisposeAsync(); s.Cdp = null; }
            var wait = (DateTime.UtcNow - started).TotalSeconds < 10 ? 5000 : 1000;
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { }
        }
        s.State = "stopped";
    }

    private IEnumerable<string> BuildArgs(Slot s, RoomConfig cfg, string profile)
    {
        var sc = s.Screen;
        var args = new List<string>
        {
            $"--user-data-dir={profile}",
            $"--remote-debugging-port={sc.DebugPort}",
            "--remote-debugging-address=127.0.0.1",
            $"--window-position={sc.X},{sc.Y}",
            $"--window-size={sc.Width},{sc.Height}",
            $"--lang={cfg.MeetLanguage}",
            "--no-first-run", "--no-default-browser-check",
            "--noerrdialogs", "--disable-infobars",
            "--disable-session-crashed-bubble", "--hide-crash-restore-bubble",
            "--disable-features=Translate,MediaRouter,GlobalMediaControls",
            "--autoplay-policy=no-user-gesture-required",
            "--use-fake-ui-for-media-stream",     // Kamera-/Mikrofon-Freigabe ohne Dialog
            "--check-for-update-interval=31536000",
            "--password-store=basic",
            "--overscroll-history-navigation=0",
            "--disable-pinch",
        };
        if (!sc.AudioOutput) args.Add("--mute-audio");   // zweite Meet-Instanz darf keinen Ton ausgeben (Echo/Doppelton)
        if (s.LoginMode)
        {
            args.Add("--start-maximized");
            args.Add("https://accounts.google.com/");
        }
        else
        {
            args.Add("--kiosk");
            args.Add(IdleUrl(sc.Role));
        }
        return args;
    }

    /// <summary>Verhindert "Chrome wurde nicht korrekt beendet"-Leisten nach Stromausfall/Kill.</summary>
    private static void SanitizeProfile(string profile)
    {
        try
        {
            foreach (var lockName in new[] { "SingletonLock", "SingletonSocket", "SingletonCookie" })
            {
                var p = Path.Combine(profile, lockName);
                if (File.Exists(p) || Directory.Exists(p)) File.Delete(p);
            }
            var prefs = Path.Combine(profile, "Default", "Preferences");
            if (!File.Exists(prefs))
            {
                // Erststart: Übersetzen, Passwort-Manager und Benachrichtigungs-Prompts aus
                Directory.CreateDirectory(Path.GetDirectoryName(prefs)!);
                File.WriteAllText(prefs, "{\"translate\":{\"enabled\":false},\"credentials_enable_service\":false," +
                    "\"profile\":{\"password_manager_enabled\":false,\"default_content_setting_values\":{\"notifications\":2}}}");
            }
            else
            {
                var t = File.ReadAllText(prefs);
                var n = t.Replace("\"exit_type\":\"Crashed\"", "\"exit_type\":\"Normal\"").Replace("\"exited_cleanly\":false", "\"exited_cleanly\":true");
                if (n != t) File.WriteAllText(prefs, n);
            }
        }
        catch { }
    }

    /// <summary>Liefert eine (wiederverwendete) CDP-Verbindung zur Seite der jeweiligen Instanz.</summary>
    public async Task<CdpClient> GetCdpAsync(ScreenRole role, CancellationToken ct)
    {
        if (!_slots.TryGetValue(role, out var s)) throw new InvalidOperationException($"Kein Browser für {role}");
        await s.CdpLock.WaitAsync(ct);
        try
        {
            if (s.Cdp is { IsOpen: true }) return s.Cdp;
            if (s.Cdp != null) await s.Cdp.DisposeAsync();
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (true)
            {
                try
                {
                    s.Cdp = await CdpClient.ConnectToPageAsync(s.Screen.DebugPort, ct);
                    await s.Cdp.SendAsync("Page.enable", ct: ct);
                    return s.Cdp;
                }
                catch when (DateTime.UtcNow < deadline) { await Task.Delay(500, ct); }
            }
        }
        finally { s.CdpLock.Release(); }
    }

    /// <summary>Verwirft die CDP-Session (entfernt dabei auch per Session injizierte Init-Skripte).</summary>
    public async Task ResetCdpAsync(ScreenRole role)
    {
        if (_slots.TryGetValue(role, out var s) && s.Cdp != null)
        {
            await s.Cdp.DisposeAsync();
            s.Cdp = null;
        }
    }
}
