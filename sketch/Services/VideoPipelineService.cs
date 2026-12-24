using System.Collections.Concurrent;
using System.Diagnostics;
using MeetRoom.Config;
using MeetRoom.Infrastructure;

namespace MeetRoom.Services;

public sealed record PipelineStatus(string Id, string Name, string State, string Device, int Restarts, string? LastError, DateTimeOffset? Since);

/// <summary>
/// RTSP (PTZ-Kamera) → ffmpeg → v4l2loopback (/dev/videoN). Chrome sieht das Gerät als normale Webcam.
/// Fällt die Kamera aus, wird ein Standbild in das Gerät geschrieben, damit Meet die Kamera nicht verliert.
/// </summary>
public sealed class VideoPipelineService(ConfigStore store, ILogger<VideoPipelineService> log) : BackgroundService
{
    private readonly ConcurrentDictionary<string, PipelineStatus> _status = new();
    private CancellationTokenSource? _runCts;
    private readonly List<Task> _tasks = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationToken _stopping;

    public IReadOnlyCollection<PipelineStatus> Status => _status.Values.ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await RestartAsync();
        try { await Task.Delay(Timeout.Infinite, stoppingToken); } catch (OperationCanceledException) { }
        await StopAllAsync();
    }

    public async Task RestartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopAllAsync();
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
            foreach (var cam in store.Current.Cameras.Where(c => c.Enabled))
                _tasks.Add(Task.Run(() => RunCameraAsync(cam, _runCts.Token)));
        }
        finally { _gate.Release(); }
    }

    private async Task StopAllAsync()
    {
        _runCts?.Cancel();
        try { await Task.WhenAll(_tasks); } catch { }
        _tasks.Clear();
        _status.Clear();
    }

    private async Task RunCameraAsync(CameraConfig cam, CancellationToken ct)
    {
        int restarts = 0;
        while (!ct.IsCancellationRequested)
        {
            if (!File.Exists(cam.Device))
            {
                Set(cam, "Gerät fehlt", restarts, $"{cam.Device} existiert nicht (v4l2loopback geladen?)");
                await Delay(5000, ct);
                continue;
            }

            var started = Stopwatch.StartNew();
            string? lastLine = null;
            Set(cam, "Verbinde", restarts, null);
            var psi = BuildRtspArgs(cam);
            var code = await SafeRun(psi, l =>
            {
                lastLine = l;
                if (started.Elapsed.TotalSeconds < 15 || l.Contains("error", StringComparison.OrdinalIgnoreCase))
                    log.LogDebug("[{Cam}] {Line}", cam.Name, l);
            }, ct, () => Set(cam, "Läuft", restarts, null));
            if (ct.IsCancellationRequested) break;

            restarts++;
            log.LogWarning("Kamera {Cam} ({Ip}) beendet (Exit {Code}) nach {Sec:F0}s: {Line}", cam.Name, cam.Ip, code, started.Elapsed.TotalSeconds, lastLine);
            Set(cam, "Fallback-Bild", restarts, lastLine);

            // 10 s Platzhalterbild schreiben, dann neu verbinden
            await SafeRun(BuildPlaceholderArgs(cam, 10), null, ct, null);
        }
    }

    private async Task<int> SafeRun(ProcessStartInfo psi, Action<string>? onLine, CancellationToken ct, Action? onStart)
    {
        try { return await ProcessRunner.RunAsync(psi, onLine, ct, _ => onStart?.Invoke()); }
        catch (Exception ex) { log.LogError(ex, "ffmpeg konnte nicht gestartet werden"); await Delay(5000, ct); return -1; }
    }

    private static ProcessStartInfo BuildRtspArgs(CameraConfig cam)
    {
        var psi = new ProcessStartInfo("ffmpeg");
        foreach (var a in new[]
        {
            "-hide_banner", "-loglevel", "warning", "-nostdin",
            "-rtsp_transport", cam.Transport,
            "-timeout", "5000000",                 // 5 s Socket-Timeout (µs)
            "-fflags", "nobuffer", "-flags", "low_delay",
            "-i", cam.BuildRtspUrl(),
            "-an",
            "-vf", $"scale={cam.Width}:{cam.Height}:force_original_aspect_ratio=decrease,pad={cam.Width}:{cam.Height}:(ow-iw)/2:(oh-ih)/2,fps={cam.Fps},format=yuv420p",
            "-f", "v4l2", cam.Device
        }) psi.ArgumentList.Add(a);
        return psi;
    }

    private static ProcessStartInfo BuildPlaceholderArgs(CameraConfig cam, int seconds)
    {
        var psi = new ProcessStartInfo("ffmpeg");
        foreach (var a in new[]
        {
            "-hide_banner", "-loglevel", "error", "-nostdin", "-re",
            "-f", "lavfi", "-i", $"color=c=0x1b2230:s={cam.Width}x{cam.Height}:r={cam.Fps}",
            "-t", seconds.ToString(),
            "-vf", "format=yuv420p",
            "-f", "v4l2", cam.Device
        }) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>Einzelbild direkt von der Kamera – zum Testen von IP/Zugangsdaten im Admin-Portal.</summary>
    public static Task<byte[]?> SnapshotAsync(CameraConfig cam) =>
        ProcessRunner.ExecBinaryAsync("ffmpeg", new[]
        {
            "-hide_banner", "-loglevel", "error", "-rtsp_transport", cam.Transport, "-timeout", "5000000",
            "-i", cam.BuildRtspUrl(), "-frames:v", "1", "-vf", "scale=960:-2", "-f", "image2", "-c:v", "mjpeg", "pipe:1"
        }, TimeSpan.FromSeconds(12));

    private void Set(CameraConfig cam, string state, int restarts, string? err) =>
        _status[cam.Id] = new PipelineStatus(cam.Id, cam.Name, state, cam.Device, restarts, err, DateTimeOffset.Now);

    private static async Task Delay(int ms, CancellationToken ct) { try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { } }
}
