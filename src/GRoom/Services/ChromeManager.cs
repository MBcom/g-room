using System.Collections.Concurrent;
using System.Diagnostics;
using GRoom.Config;
using GRoom.Infrastructure;

namespace GRoom.Services;

/// <param name="State">starting, waiting-for-display, running, restarting or stopped</param>
/// <param name="Message">Why the browser is not running, or null</param>
public sealed record BrowserStatus(ScreenRole Role, string State, int? Pid, int Restarts, bool LoginMode, string? Message = null);

/// <summary>
/// Runs one Chrome instance per screen (own profile, own debug port, kiosk window on that monitor)
/// and keeps it alive. Everything else happens through CDP.
/// </summary>
public sealed class ChromeManager(ConfigStore store, ILogger<ChromeManager> log, AppEnvironment environment, XDisplay xDisplay) : BackgroundService
{
    private const string WaitingForDisplay = "waiting-for-display";
    /// <summary>After running this long, a crash counts as a new problem and not as a repetition.</summary>
    private static readonly TimeSpan StableAfter = TimeSpan.FromMinutes(1);

    // Replaced in tests
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    private sealed class Slot
    {
        public required ScreenConfig Screen;
        public CancellationTokenSource Cts = new();
        public Task? Loop;
        public int? Pid;
        public int Restarts;
        public bool LoginMode;
        /// <summary>State and message change together, so they are one reference.</summary>
        public volatile Tuple<string, string?> Current = Tuple.Create("starting", (string?)null);
        public void Set(string state, string? message = null) => Current = Tuple.Create(state, message);
        public CdpClient? Cdp;
        public readonly SemaphoreSlim CdpLock = new(1, 1);
    }

    private readonly ConcurrentDictionary<ScreenRole, Slot> _slots = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationToken _stopping;
    private int LocalPort => environment.LocalPort;

    private static readonly string[] ChromeCandidates = { "/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser" };

    /// <summary>The configured path if it exists, otherwise the first installed browser.</summary>
    public static string ResolveChromePath(string? configured, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var wanted = string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
        if (wanted != null && exists(wanted)) return wanted;
        return ChromeCandidates.FirstOrDefault(exists) ?? wanted ?? ChromeCandidates[0];
    }

    public string ProfileRoot => Path.Combine(store.DataDir, "profiles");
    public string IdleUrl(ScreenRole r) => r switch
    {
        ScreenRole.Calendar => $"http://127.0.0.1:{LocalPort}/touch/",
        ScreenRole.Info => $"http://127.0.0.1:{LocalPort}/info/",
        _ => $"http://127.0.0.1:{LocalPort}/idle/?role={r}"
    };

    public IReadOnlyCollection<BrowserStatus> Status =>
        _slots.Values.Select(s =>
        {
            var (state, message) = s.Current;
            return new BrowserStatus(s.Screen.Role, state, state == "running" ? s.Pid : null, s.Restarts, s.LoginMode, message);
        }).ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await Task.Delay(2500, stoppingToken); // let audio and video come up first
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

    /// <summary>Restarts the instance without kiosk on accounts.google.com so the room account can be signed in once.</summary>
    public Task SetLoginModeAsync(ScreenRole role, bool login) => RestartSlotAsync(role, login);

    private async Task RestartSlotAsync(ScreenRole role, bool login)
    {
        var screen = store.Current.Screens.FirstOrDefault(s => s.Role == role)
                     ?? throw new ArgumentException($"No screen is assigned to {role}");
        await _gate.WaitAsync();
        try
        {
            if (_slots.TryRemove(role, out var old)) await StopSlotAsync(old);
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

        var backoff = new Backoff(TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(5));
        while (!ct.IsCancellationRequested)
        {
            string display;
            try
            {
                display = await xDisplay.WaitAsync(cfg.XDisplay, () =>
                {
                    s.Set(WaitingForDisplay, $"waiting for X display {XDisplay.NameOf(cfg.XDisplay)}");
                    backoff.Reset(); // earlier crashes were probably caused by the missing display
                }, ct);
            }
            catch (OperationCanceledException) { break; }

            SanitizeProfile(profile);
            var psi = new ProcessStartInfo(ResolveChromePath(cfg.ChromePath));
            psi.Environment["DISPLAY"] = display;
            foreach (var a in BuildArgs(s, cfg, profile)) psi.ArgumentList.Add(a);

            var running = Stopwatch.StartNew();
            string problem;
            s.Pid = null;
            s.Set("running");
            log.LogInformation("Starting Chrome for {Role} (port {Port}{Login})", s.Screen.Role, s.Screen.DebugPort, s.LoginMode ? ", sign-in mode" : "");
            try
            {
                var code = await ProcessRunner.RunAsync(psi, l => { if (l.Contains("ERROR")) log.LogDebug("[chrome {R}] {L}", s.Screen.Role, l); }, ct, p => s.Pid = p.Id);
                if (ct.IsCancellationRequested) break;
                problem = $"Chrome exited with code {code}";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                problem = $"Chrome could not be started: {ex.Message}";
            }

            if (running.Elapsed >= StableAfter) backoff.Reset();
            var wait = backoff.Next();
            problem += $", next start in {wait.TotalSeconds:0} s";
            log.LogWarning("[{Role}] {Problem}", s.Screen.Role, problem);
            s.Restarts++;
            s.Set("restarting", problem);
            if (s.Cdp != null) { await s.Cdp.DisposeAsync(); s.Cdp = null; }
            try { await Delay(wait, ct); } catch (OperationCanceledException) { }
        }
        s.Set("stopped");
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
            "--use-fake-ui-for-media-stream",     // grant camera/microphone without a prompt
            "--check-for-update-interval=31536000",
            "--password-store=basic",
            "--overscroll-history-navigation=0",
            "--disable-pinch",
        };
        if (!sc.AudioOutput) args.Add("--mute-audio");   // a second audible Meet instance would cause echo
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

    /// <summary>Avoids "Chrome did not shut down correctly" bars after a power cut or kill.</summary>
    private static void SanitizeProfile(string profile)
    {
        try
        {
            foreach (var lockName in new[] { "SingletonLock", "SingletonSocket", "SingletonCookie" })
            {
                File.Delete(Path.Combine(profile, lockName)); // dangling symlinks; no-op if missing
            }
            var prefs = Path.Combine(profile, "Default", "Preferences");
            if (!File.Exists(prefs))
            {
                // First start: turn off translate, password manager and notification prompts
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

    /// <summary>Returns a (reused) CDP connection to the page of that instance.</summary>
    public async Task<CdpClient> GetCdpAsync(ScreenRole role, CancellationToken ct)
    {
        if (!_slots.TryGetValue(role, out var s)) throw new InvalidOperationException($"No browser for {role}");
        await s.CdpLock.WaitAsync(ct);
        try
        {
            if (s.Cdp is { IsOpen: true }) return s.Cdp;
            if (s.Cdp != null) await s.Cdp.DisposeAsync();
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (true)
            {
                // Without a display no browser will come up in time; say so instead of running into the timeout
                if (s.Current is (WaitingForDisplay, var message)) throw new InvalidOperationException($"Screen {role} is {message}");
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

    /// <summary>Drops the CDP session, and with it the init scripts injected through it.</summary>
    public async Task ResetCdpAsync(ScreenRole role)
    {
        if (_slots.TryGetValue(role, out var s) && s.Cdp != null)
        {
            await s.Cdp.DisposeAsync();
            s.Cdp = null;
        }
    }

    /// <summary>Shows each screen's number for a few seconds (numbers = order in the configuration).</summary>
    public async Task IdentifyAsync()
    {
        var screens = store.Current.Screens;
        await Task.WhenAll(screens.Select(async (sc, i) =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try
            {
                var cdp = await GetCdpAsync(sc.Role, cts.Token);
                await cdp.EvaluateAsync($$"""
                    (() => {
                      const d = document.createElement('div');
                      d.textContent = '{{i + 1}}';
                      d.style.cssText = 'position:fixed;inset:0;z-index:2147483647;display:grid;place-items:center;background:#0F1420;color:#E9EDF5;font:700 60vh system-ui,sans-serif';
                      document.documentElement.appendChild(d);
                      setTimeout(() => d.remove(), 5000);
                    })()
                    """, cts.Token);
            }
            catch (Exception ex) { log.LogWarning("Could not identify screen {No} ({Role}): {Msg}", i + 1, sc.Role, ex.Message); }
        }));
    }
}
