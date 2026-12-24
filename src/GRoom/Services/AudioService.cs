using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GRoom.Config;
using GRoom.Infrastructure;

namespace GRoom.Services;

public sealed record AudioDevice(string Name, string Description);

/// <summary>
/// Builds the audio chain on PipeWire (pipewire-pulse / pactl):
///   USB microphone ─┐
///   Stem Hub (USB/Dante AVIO or AES67 RTP) ─┴─► groom_mix (null sink) ─► [WebRTC AEC] ─► "G-Room-Mic" (default source)
///                                              room speakers ◄─ "G-Room-Speaker" (default sink) ◄─ Chrome
/// </summary>
public sealed class AudioService(ConfigStore store, ILogger<AudioService> log) : BackgroundService
{
    public const string MixSink = "groom_mix";
    public const string MicSource = "groom_mic";
    public const string SpeakerSink = "groom_speaker";
    public const string MicLabel = "G-Room-Mic";

    /// <summary>PipeWire's stand-in while there is no real output device.</summary>
    private const string DummySink = "auto_null";

    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>Wakes the retry loop after ApplyAsync, which may have changed <see cref="_retryMs"/>.</summary>
    private readonly SemaphoreSlim _applied = new(0);
    private readonly Backoff _backoff = new(TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
    /// <summary>Delay before the next attempt, or Timeout.Infinite if nothing is left to do.</summary>
    private volatile int _retryMs = Timeout.Infinite;
    /// <summary>The chain that is up, or null if it has to be built.</summary>
    private Chain? _chain;
    private string? _lastProblem;
    private CancellationTokenSource? _rtpCts;
    private readonly List<Task> _rtpTasks = new();
    private CancellationToken _stopping;
    private volatile string _state = "init";
    /// <summary>For display. Starts with "ok", "warning", "waiting" or "error".</summary>
    public string State => _state;
    /// <summary>Speaker volume (0-100), null while unknown.</summary>
    public int? VolumePercent { get; private set; }

    // Replaced in tests
    internal Func<string[], Task<(int Exit, string Out)>> RunPactl { get; init; } = args => ProcessRunner.ExecAsync("pactl", args);
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <param name="DefaultSink">Sink to make the default, or "" to leave the default alone</param>
    /// <param name="Summary">Inputs and echo cancellation in words</param>
    /// <param name="Warning">What is missing although the chain is up, or null</param>
    private sealed record Chain(string DefaultSink, string Summary, string? Warning);
    private sealed class SoundServerNotReadyException(string message) : Exception(message);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await ApplyAsync();
        try
        {
            while (true)
                if (!await _applied.WaitAsync(_retryMs, stoppingToken)) await AttemptAsync(rebuild: false);
        }
        catch (OperationCanceledException) { }
        _rtpCts?.Cancel();
        await UnloadOwnModulesAsync();
    }

    /// <summary>Builds the audio chain from the current settings. If that fails, it is retried in the background.</summary>
    public async Task ApplyAsync()
    {
        await AttemptAsync(rebuild: true);
        _applied.Release();
    }

    /// <summary>One attempt. A chain that is already up is only torn down with <paramref name="rebuild"/>, since a meeting may be using it.</summary>
    internal async Task AttemptAsync(bool rebuild)
    {
        await _gate.WaitAsync();
        try
        {
            if (rebuild) { _chain = null; _backoff.Reset(); _lastProblem = null; }
            await EnsureServerAsync();
            _chain ??= await BuildAsync(store.Current.Audio);
            var pending = await SetDefaultsAsync(_chain);
            VolumePercent = await ReadVolumeAsync();

            var warning = pending ?? _chain.Warning;
            _state = $"{(warning is null ? "ok" : "warning")} ({_chain.Summary}{(warning is null ? "" : ", " + warning)})";
            if (pending is null)
            {
                _retryMs = Timeout.Infinite;
                _lastProblem = null;
                log.LogInformation("Audio chain: {State}", _state);
            }
            else RetryLater(pending);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { _retryMs = Timeout.Infinite; }
        catch (SoundServerNotReadyException ex)
        {
            _chain = null; // our modules are gone together with the server
            _state = "waiting for the sound server (PipeWire)";
            RetryLater($"{_state}: {ex.Message}");
        }
        catch (Exception ex)
        {
            _state = $"error: {ex.Message} (retrying)";
            RetryLater(ex.Message);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Logs a problem once, not on every attempt.</summary>
    private void RetryLater(string problem)
    {
        _retryMs = (int)_backoff.Next().TotalMilliseconds;
        if (problem != _lastProblem) log.LogWarning("Audio setup incomplete, retrying in the background: {Problem}", problem);
        _lastProblem = problem;
    }

    private async Task EnsureServerAsync()
    {
        var (code, o) = await RunPactl(new[] { "info" });
        if (code != 0) throw new SoundServerNotReadyException(o.Trim().Split('\n')[0]);
    }

    private async Task<Chain> BuildAsync(AudioSettings cfg)
    {
        _rtpCts?.Cancel();
        try { await Task.WhenAll(_rtpTasks); } catch { }
        _rtpTasks.Clear();
        await UnloadOwnModulesAsync();

        await Pactl("load-module", "module-null-sink", $"sink_name={MixSink}", "rate=48000", "channels=1",
            "sink_properties=device.description=G-Room-Mix");
        await RequireAsync("sinks", MixSink);

        _rtpCts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        var rtpToken = _rtpCts.Token;
        int active = 0;
        foreach (var input in cfg.Inputs.Where(i => i.Enabled))
        {
            switch (input.Kind)
            {
                case AudioInputKind.PulseSource when !string.IsNullOrWhiteSpace(input.PulseSource):
                    // One unplugged microphone must not take down the whole chain
                    try
                    {
                        // At boot, devices show up a little later than the server
                        var present = await WaitForNodeAsync("sources", input.PulseSource);
                        // Loaded in any case: PipeWire connects the loopback when the microphone is plugged in later
                        await Pactl("load-module", "module-loopback", $"source={input.PulseSource}", $"sink={MixSink}",
                            "latency_msec=30", "source_dont_move=true", "sink_dont_move=true");
                        if (!present) throw new InvalidOperationException($"{input.PulseSource} not found");
                        await Pactl("set-source-volume", input.PulseSource, $"{input.VolumePercent}%");
                        active++;
                        log.LogInformation("Audio input {Name}: {Src}", input.Name, input.PulseSource);
                    }
                    catch (InvalidOperationException ex) { log.LogWarning("Audio input {Name} is not available: {Msg}", input.Name, ex.Message); }
                    break;
                case AudioInputKind.Aes67Rtp:
                    active++;
                    _rtpTasks.Add(Task.Run(() => RunRtpReceiverAsync(input, rtpToken)));
                    break;
                default:
                    log.LogWarning("Audio input {Name} has no source configured", input.Name);
                    break;
            }
        }

        var wanted = cfg.Inputs.Count(i => i.Enabled);
        var warnings = new List<string>();
        if (wanted == 0) warnings.Add("no microphone set up");
        else if (active < wanted) warnings.Add("microphone missing");

        var speakers = await SpeakersAsync(cfg.OutputSink);
        if (speakers == "") warnings.Add("no speakers found");
        else if (!await WaitForNodeAsync("sinks", speakers)) warnings.Add($"speakers {speakers} not found");

        if (cfg.EchoCancel)
        {
            var aec = new List<string> { "load-module", "module-echo-cancel", "aec_method=webrtc", $"source_master={MixSink}.monitor" };
            if (speakers != "") aec.Add($"sink_master={speakers}");
            aec.AddRange(new[] { $"source_name={MicSource}", $"sink_name={SpeakerSink}",
                $"source_properties=device.description={MicLabel}", "sink_properties=device.description=G-Room-Speaker" });
            await Pactl(aec.ToArray());
            await RequireAsync("sinks", SpeakerSink);
        }
        else
        {
            await Pactl("load-module", "module-remap-source", $"master={MixSink}.monitor",
                $"source_name={MicSource}", $"source_properties=device.description={MicLabel}");
        }
        await RequireAsync("sources", MicSource);

        return new Chain(cfg.EchoCancel ? SpeakerSink : speakers,
            $"{active} of {wanted} inputs, echo cancellation {(cfg.EchoCancel ? "on" : "off")}",
            warnings.Count == 0 ? null : string.Join(", ", warnings));
    }

    /// <summary>
    /// Makes our devices the defaults. The server refuses this ("No such entity") for unknown devices and
    /// also until its session manager (WirePlumber) runs. Returns what is still open, or null.
    /// </summary>
    private async Task<string?> SetDefaultsAsync(Chain chain)
    {
        var open = new List<string>();
        if (chain.DefaultSink != "" && (await RunPactl(new[] { "set-default-sink", chain.DefaultSink })).Exit != 0) open.Add("default speakers");
        if ((await RunPactl(new[] { "set-default-source", MicSource })).Exit != 0) open.Add("default microphone");
        return open.Count == 0 ? null : $"{string.Join(" and ", open)} not set yet";
    }

    /// <summary>Loading a module returns before its devices exist, so wait for them (about 5 s).</summary>
    private async Task<bool> WaitForNodeAsync(string kind, string name)
    {
        var backoff = new Backoff(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1));
        for (var i = 0; ; i++)
        {
            if ((await NamesAsync(kind)).Contains(name)) return true;
            if (i == 7) return false;
            await Delay(backoff.Next(), _stopping);
        }
    }

    private async Task RequireAsync(string kind, string name)
    {
        if (!await WaitForNodeAsync(kind, name)) throw new InvalidOperationException($"{name} is not in the list of audio {kind}");
    }

    private async Task<List<string>> NamesAsync(string kind)
    {
        var (code, o) = await RunPactl(new[] { "list", "short", kind });
        return code == 0 ? ParseNames(o) : new();
    }

    /// <summary>"52\tgroom_mix\tPipeWire\tfloat32le 1ch 48000Hz\tIDLE"</summary>
    internal static List<string> ParseNames(string o) =>
        o.Split('\n').Select(l => l.Split('\t')).Where(f => f.Length > 1).Select(f => f[1].Trim()).ToList();

    /// <summary>The configured speakers, else the system default, or "" if there is no output device.</summary>
    private async Task<string> SpeakersAsync(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        // The default can still point to our own sink that was just unloaded, or devices are still being detected
        var backoff = new Backoff(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1));
        for (var i = 0; ; i++)
        {
            var (code, o) = await RunPactl(new[] { "get-default-sink" });
            var s = o.Trim();
            if (code == 0 && s != "" && s != DummySink && !OwnName(s) && !s.StartsWith('@')) return s;
            if (i == 5) return "";
            await Delay(backoff.Next(), _stopping);
        }
    }

    /// <summary>
    /// Receives AES67/RTP (e.g. a Stem Hub Dante channel in AES67 mode) with ffmpeg and plays it into the mix.
    /// </summary>
    private async Task RunRtpReceiverAsync(AudioInputConfig input, CancellationToken ct)
    {
        var sdpPath = Path.Combine(store.DataDir, $"rtp-{input.Id}.sdp");
        var origin = string.IsNullOrWhiteSpace(input.Ip) ? "0.0.0.0" : input.Ip;
        var sdp = new StringBuilder()
            .AppendLine("v=0")
            .AppendLine($"o=- 1 1 IN IP4 {origin}")
            .AppendLine($"s=G-Room {input.Name}")
            .AppendLine($"c=IN IP4 {input.MulticastGroup}/32")
            .AppendLine("t=0 0")
            .AppendLine($"m=audio {input.Port} RTP/AVP {input.PayloadType}")
            .AppendLine($"a=rtpmap:{input.PayloadType} {input.Encoding}/{input.SampleRate}/{input.Channels}")
            .AppendLine("a=recvonly")
            .ToString();
        await File.WriteAllTextAsync(sdpPath, sdp, ct);

        while (!ct.IsCancellationRequested)
        {
            var psi = new ProcessStartInfo("ffmpeg");
            foreach (var a in new[]
            {
                "-hide_banner", "-loglevel", "warning", "-nostdin",
                "-protocol_whitelist", "file,udp,rtp", "-fflags", "nobuffer",
                "-i", sdpPath,
                "-af", $"volume={input.VolumePercent / 100.0:0.00}",
                "-ac", "1", "-ar", "48000",
                "-f", "pulse", "-device", MixSink, $"groom-rtp-{input.Id}"
            }) psi.ArgumentList.Add(a);

            log.LogInformation("RTP receiver {Name} on {Group}:{Port}", input.Name, input.MulticastGroup, input.Port);
            try
            {
                var code = await ProcessRunner.RunAsync(psi, l => log.LogDebug("[rtp {Id}] {L}", input.Id, l), ct);
                if (!ct.IsCancellationRequested) log.LogWarning("RTP receiver {Name} stopped (exit {Code})", input.Name, code);
            }
            catch (Exception ex) { log.LogError(ex, "ffmpeg (RTP) failed"); }
            try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { }
        }
    }

    private async Task UnloadOwnModulesAsync()
    {
        var (_, outp) = await RunPactl(new[] { "list", "modules", "short" });
        foreach (var line in outp.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!OwnModule(line)) continue;
            var id = line.Split('\t')[0].Trim();
            if (int.TryParse(id, out _)) await RunPactl(new[] { "unload-module", id });
        }
    }

    private static bool OwnName(string name) => name.StartsWith("groom_") || name.StartsWith("meetroom_");
    /// <summary>"meetroom_" cleans up after the pre-release name.</summary>
    internal static bool OwnModule(string line) => line.Contains("=groom_") || line.Contains("=meetroom_");

    public async Task<int?> SetVolumeAsync(int percent)
    {
        await Pactl("set-sink-volume", "@DEFAULT_SINK@", $"{Math.Clamp(percent, 0, 100)}%");
        return VolumePercent = await ReadVolumeAsync();
    }

    private async Task<int?> ReadVolumeAsync()
    {
        var (code, o) = await RunPactl(new[] { "get-sink-volume", "@DEFAULT_SINK@" });
        return code == 0 ? ParseVolume(o) : null;
    }

    /// <summary>"Volume: front-left: 39322 /  60% / -13.31 dB, ..."</summary>
    internal static int? ParseVolume(string o) =>
        Regex.Match(o, @"/\s*(\d+)%") is { Success: true } m ? Math.Min(100, int.Parse(m.Groups[1].Value)) : null;

    /// <summary>Records the room microphone briefly and returns its peak in dBFS, or null if nothing could be recorded.</summary>
    public static async Task<double?> MeasurePeakAsync()
    {
        var (_, o) = await ProcessRunner.ExecAsync("ffmpeg", new[]
        {
            "-hide_banner", "-nostdin", "-f", "pulse", "-i", MicSource, "-t", "1", "-af", "volumedetect", "-f", "null", "-"
        }, TimeSpan.FromSeconds(6));
        return ParsePeak(o);
    }

    internal static double? ParsePeak(string ffmpegOutput) =>
        Regex.Match(ffmpegOutput, @"max_volume:\s*(-?[\d.]+) dB") is { Success: true } m
            ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;

    public static async Task<bool> PlayTestToneAsync()
    {
        var (code, _) = await ProcessRunner.ExecAsync("ffmpeg", new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-re", "-f", "lavfi", "-i", "sine=frequency=440:duration=1.5",
            "-af", "volume=0.5", "-f", "pulse", "groom-test-tone"
        }, TimeSpan.FromSeconds(6));
        return code == 0;
    }

    private async Task Pactl(params string[] args)
    {
        var (code, outp) = await RunPactl(args);
        if (code != 0) throw new InvalidOperationException($"pactl {string.Join(' ', args.Take(2))}: {outp.Trim()}");
    }

    public static Task<List<AudioDevice>> ListSourcesAsync() => ListAsync("sources");
    public static Task<List<AudioDevice>> ListSinksAsync() => ListAsync("sinks");

    private static async Task<List<AudioDevice>> ListAsync(string kind)
    {
        var (code, json) = await ProcessRunner.ExecAsync("pactl", new[] { "-f", "json", "list", kind });
        var result = new List<AudioDevice>();
        if (code != 0) return result;
        try
        {
            foreach (var n in JsonNode.Parse(json)!.AsArray())
            {
                var name = (string?)n!["name"] ?? "";
                if (OwnName(name) || name == DummySink || name.EndsWith(".monitor")) continue;
                result.Add(new AudioDevice(name, (string?)n["description"] ?? name));
            }
        }
        catch { }
        return result;
    }
}
