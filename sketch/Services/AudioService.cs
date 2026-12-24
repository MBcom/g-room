using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using MeetRoom.Config;
using MeetRoom.Infrastructure;

namespace MeetRoom.Services;

public sealed record AudioDevice(string Name, string Description);

/// <summary>
/// Baut die Audio-Kette über PipeWire (pipewire-pulse / pactl):
///   USB-Sprechermikro ─┐
///   Stem Hub (USB/Dante-AVIO oder AES67-RTP) ─┼─► meetroom_mix (null-sink) ─► [WebRTC-AEC] ─► "MeetRoom-Mic" (Default-Quelle)
///                                              Raumlautsprecher ◄─ "MeetRoom-Speaker" (Default-Senke) ◄─ Chrome
/// </summary>
public sealed class AudioService(ConfigStore store, ILogger<AudioService> log) : BackgroundService
{
    public const string MixSink = "meetroom_mix";
    public const string MicSource = "meetroom_mic";
    public const string SpeakerSink = "meetroom_speaker";
    public const string MicLabel = "MeetRoom-Mic";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _rtpCts;
    private readonly List<Task> _rtpTasks = new();
    private CancellationToken _stopping;
    public string State { get; private set; } = "init";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await Task.Delay(1500, stoppingToken); // PipeWire nach Login etwas Zeit geben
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
                "sink_properties=device.description=MeetRoom-Mix");

            _rtpCts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
            foreach (var input in cfg.Inputs.Where(i => i.Enabled))
            {
                switch (input.Kind)
                {
                    case AudioInputKind.PulseSource when !string.IsNullOrWhiteSpace(input.PulseSource):
                        await Pactl("load-module", "module-loopback", $"source={input.PulseSource}", $"sink={MixSink}",
                            "latency_msec=30", "source_dont_move=true", "sink_dont_move=true");
                        await Pactl("set-source-volume", input.PulseSource, $"{input.VolumePercent}%");
                        log.LogInformation("Audio-Eingang {Name}: {Src}", input.Name, input.PulseSource);
                        break;
                    case AudioInputKind.Aes67Rtp:
                        var inp = input;
                        _rtpTasks.Add(Task.Run(() => RunRtpReceiverAsync(inp, _rtpCts.Token)));
                        break;
                    default:
                        log.LogWarning("Audio-Eingang {Name} hat keine Quelle konfiguriert", input.Name);
                        break;
                }
            }

            var outSink = string.IsNullOrWhiteSpace(cfg.OutputSink) ? await DefaultSinkAsync() : cfg.OutputSink;
            if (cfg.EchoCancel)
            {
                await Pactl("load-module", "module-echo-cancel", "aec_method=webrtc",
                    $"source_master={MixSink}.monitor", $"sink_master={outSink}",
                    $"source_name={MicSource}", $"sink_name={SpeakerSink}",
                    $"source_properties=device.description={MicLabel}",
                    "sink_properties=device.description=MeetRoom-Speaker");
                await Pactl("set-default-sink", SpeakerSink);
            }
            else
            {
                await Pactl("load-module", "module-remap-source", $"master={MixSink}.monitor",
                    $"source_name={MicSource}", $"source_properties=device.description={MicLabel}");
                if (!string.IsNullOrWhiteSpace(outSink)) await Pactl("set-default-sink", outSink);
            }
            await Pactl("set-default-source", MicSource);
            State = $"ok ({cfg.Inputs.Count(i => i.Enabled)} Eingänge, AEC {(cfg.EchoCancel ? "an" : "aus")})";
        }
        catch (Exception ex)
        {
            State = "Fehler: " + ex.Message;
            log.LogError(ex, "Audio-Setup fehlgeschlagen");
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// AES67/RTP-Empfang (z. B. Stem Hub Dante-Kanal im AES67-Modus, oder eine Inferno-/Dante-Bridge) via ffmpeg → Pulse-Senke.
    /// </summary>
    private async Task RunRtpReceiverAsync(AudioInputConfig input, CancellationToken ct)
    {
        var sdpPath = Path.Combine(store.DataDir, $"rtp-{input.Id}.sdp");
        var origin = string.IsNullOrWhiteSpace(input.Ip) ? "0.0.0.0" : input.Ip;
        var sdp = new StringBuilder()
            .AppendLine("v=0")
            .AppendLine($"o=- 1 1 IN IP4 {origin}")
            .AppendLine($"s=MeetRoom {input.Name}")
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
                "-f", "pulse", "-device", MixSink, $"meetroom-rtp-{input.Id}"
            }) psi.ArgumentList.Add(a);

            log.LogInformation("RTP-Empfang {Name} auf {Group}:{Port}", input.Name, input.MulticastGroup, input.Port);
            try
            {
                var code = await ProcessRunner.RunAsync(psi, l => log.LogDebug("[rtp {Id}] {L}", input.Id, l), ct);
                if (!ct.IsCancellationRequested) log.LogWarning("RTP-Empfänger {Name} beendet (Exit {Code})", input.Name, code);
            }
            catch (Exception ex) { log.LogError(ex, "ffmpeg (RTP) Fehler"); }
            try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { }
        }
    }

    private async Task UnloadOwnModulesAsync()
    {
        var (_, outp) = await ProcessRunner.ExecAsync("pactl", new[] { "list", "modules", "short" });
        foreach (var line in outp.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("meetroom", StringComparison.OrdinalIgnoreCase)) continue;
            var id = line.Split('\t')[0].Trim();
            if (int.TryParse(id, out _)) await ProcessRunner.ExecAsync("pactl", new[] { "unload-module", id });
        }
    }

    private async Task<string> DefaultSinkAsync()
    {
        var (_, o) = await ProcessRunner.ExecAsync("pactl", new[] { "get-default-sink" });
        var s = o.Trim();
        return s.StartsWith("meetroom") ? "" : s;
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
                if (name.StartsWith("meetroom") || name.EndsWith(".monitor")) continue;
                result.Add(new AudioDevice(name, (string?)n["description"] ?? name));
            }
        }
        catch { }
        return result;
    }
}
