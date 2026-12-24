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

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _rtpCts;
    private readonly List<Task> _rtpTasks = new();
    private CancellationToken _stopping;
    public string State { get; private set; } = "init";
    /// <summary>Speaker volume (0-100), null while unknown.</summary>
    public int? VolumePercent { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await Task.Delay(1500, stoppingToken); // give PipeWire some time after login
        await ApplyAsync();
        try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { }
        _rtpCts?.Cancel();
        await UnloadOwnModulesAsync();
    }

    public async Task ApplyAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var cfg = store.Current.Audio;
            _rtpCts?.Cancel();
            try { await Task.WhenAll(_rtpTasks); } catch { }
            _rtpTasks.Clear();
            await UnloadOwnModulesAsync();

            await Pactl("load-module", "module-null-sink", $"sink_name={MixSink}", "rate=48000", "channels=1",
                "sink_properties=device.description=G-Room-Mix");

            _rtpCts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
            int active = 0;
            foreach (var input in cfg.Inputs.Where(i => i.Enabled))
            {
                switch (input.Kind)
                {
                    case AudioInputKind.PulseSource when !string.IsNullOrWhiteSpace(input.PulseSource):
                        // One unplugged microphone must not take down the whole chain
                        try
                        {
                            await Pactl("load-module", "module-loopback", $"source={input.PulseSource}", $"sink={MixSink}",
                                "latency_msec=30", "source_dont_move=true", "sink_dont_move=true");
                            await Pactl("set-source-volume", input.PulseSource, $"{input.VolumePercent}%");
                            active++;
                            log.LogInformation("Audio input {Name}: {Src}", input.Name, input.PulseSource);
                        }
                        catch (InvalidOperationException ex) { log.LogWarning("Audio input {Name} is not available: {Msg}", input.Name, ex.Message); }
                        break;
                    case AudioInputKind.Aes67Rtp:
                        var inp = input;
                        active++;
                        _rtpTasks.Add(Task.Run(() => RunRtpReceiverAsync(inp, _rtpCts.Token)));
                        break;
                    default:
                        log.LogWarning("Audio input {Name} has no source configured", input.Name);
                        break;
                }
            }

            var outSink = string.IsNullOrWhiteSpace(cfg.OutputSink) ? await DefaultSinkAsync() : cfg.OutputSink;
            if (cfg.EchoCancel)
            {
                var aec = new List<string> { "load-module", "module-echo-cancel", "aec_method=webrtc", $"source_master={MixSink}.monitor" };
                if (outSink != "") aec.Add($"sink_master={outSink}");
                aec.AddRange(new[] { $"source_name={MicSource}", $"sink_name={SpeakerSink}",
                    $"source_properties=device.description={MicLabel}", "sink_properties=device.description=G-Room-Speaker" });
                await Pactl(aec.ToArray());
                await Pactl("set-default-sink", SpeakerSink);
            }
            else
            {
                await Pactl("load-module", "module-remap-source", $"master={MixSink}.monitor",
                    $"source_name={MicSource}", $"source_properties=device.description={MicLabel}");
                if (!string.IsNullOrWhiteSpace(outSink)) await Pactl("set-default-sink", outSink);
            }
            await Pactl("set-default-source", MicSource);
            VolumePercent = await ReadVolumeAsync();
            var wanted = cfg.Inputs.Count(i => i.Enabled);
            State = $"{(active == wanted && active > 0 ? "ok" : "warning")} ({active} of {wanted} inputs, echo cancellation {(cfg.EchoCancel ? "on" : "off")})";
        }
        catch (Exception ex)
        {
            State = "error: " + ex.Message;
            log.LogError(ex, "Audio setup failed");
        }
        finally { _gate.Release(); }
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
        var (_, outp) = await ProcessRunner.ExecAsync("pactl", new[] { "list", "modules", "short" });
        foreach (var line in outp.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!OwnModule(line)) continue;
            var id = line.Split('\t')[0].Trim();
            if (int.TryParse(id, out _)) await ProcessRunner.ExecAsync("pactl", new[] { "unload-module", id });
        }
    }

    private async Task<string> DefaultSinkAsync()
    {
        var (code, o) = await ProcessRunner.ExecAsync("pactl", new[] { "get-default-sink" });
        var s = o.Trim();
        return code != 0 || OwnName(s) || s.StartsWith('@') ? "" : s;
    }

    private static bool OwnName(string name) => name.StartsWith("groom_") || name.StartsWith("meetroom_");
    /// <summary>"meetroom_" cleans up after the pre-release name.</summary>
    internal static bool OwnModule(string line) => line.Contains("=groom_") || line.Contains("=meetroom_");

    public async Task<int?> SetVolumeAsync(int percent)
    {
        await Pactl("set-sink-volume", "@DEFAULT_SINK@", $"{Math.Clamp(percent, 0, 100)}%");
        return VolumePercent = await ReadVolumeAsync();
    }

    private static async Task<int?> ReadVolumeAsync()
    {
        var (code, o) = await ProcessRunner.ExecAsync("pactl", new[] { "get-sink-volume", "@DEFAULT_SINK@" });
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
        var (code, outp) = await ProcessRunner.ExecAsync("pactl", args);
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
                if (OwnName(name) || name.EndsWith(".monitor")) continue;
                result.Add(new AudioDevice(name, (string?)n["description"] ?? name));
            }
        }
        catch { }
        return result;
    }
}
