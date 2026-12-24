using System.Collections.Concurrent;
using System.Diagnostics;
using GRoom.Config;
using GRoom.Infrastructure;

namespace GRoom.Services;

public sealed record PipelineStatus(string Id, string Name, string State, string Device, int Restarts, string? LastError, DateTimeOffset? Since);

/// <summary>
/// RTSP camera → ffmpeg → v4l2loopback (/dev/videoN). Chrome sees the device as an ordinary webcam.
/// While a camera is down a still image keeps the device alive, so Meet does not lose it.
/// USB cameras need no pipeline; Chrome opens them directly.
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
                _tasks.Add(Task.Run(() => cam.Kind == CameraKind.Usb ? WatchUsbAsync(cam, _runCts.Token) : RunCameraAsync(cam, _runCts.Token)));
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

    private async Task WatchUsbAsync(CameraConfig cam, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (File.Exists(cam.Device)) Set(cam, "running", 0, null);
            else Set(cam, "device-missing", 0, $"{cam.Device} does not exist (camera unplugged?)");
            await Delay(5000, ct);
        }
    }

    private async Task RunCameraAsync(CameraConfig cam, CancellationToken ct)
    {
        int restarts = 0;
        while (!ct.IsCancellationRequested)
        {
            if (!File.Exists(cam.Device))
            {
                Set(cam, "device-missing", restarts, $"{cam.Device} does not exist (v4l2loopback loaded?)");
                await Delay(5000, ct);
                continue;
            }

            var started = Stopwatch.StartNew();
            string? lastLine = null;
            Set(cam, "connecting", restarts, null);
            var psi = BuildRtspArgs(cam);
            var code = await SafeRun(psi, l =>
            {
                l = ProcessRunner.Redact(l);
                lastLine = l;
                if (started.Elapsed.TotalSeconds < 15 || l.Contains("error", StringComparison.OrdinalIgnoreCase))
                    log.LogDebug("[{Cam}] {Line}", cam.Name, l);
            }, ct, () => Set(cam, "running", restarts, null));
            if (ct.IsCancellationRequested) break;

            restarts++;
            log.LogWarning("Camera {Cam} ({Ip}) stopped (exit {Code}) after {Sec:F0}s: {Line}", cam.Name, cam.Ip, code, started.Elapsed.TotalSeconds, lastLine);
            Set(cam, "fallback", restarts, lastLine);

            // Write a placeholder image for 10 s, then reconnect
            await SafeRun(BuildPlaceholderArgs(cam, 10), null, ct, null);
        }
    }

    private async Task<int> SafeRun(ProcessStartInfo psi, Action<string>? onLine, CancellationToken ct, Action? onStart)
    {
        try { return await ProcessRunner.RunAsync(psi, onLine, ct, _ => onStart?.Invoke()); }
        catch (Exception ex) { log.LogError(ex, "ffmpeg could not be started"); await Delay(5000, ct); return -1; }
    }

    private static ProcessStartInfo BuildRtspArgs(CameraConfig cam)
    {
        var psi = new ProcessStartInfo("ffmpeg");
        foreach (var a in new[]
        {
            "-hide_banner", "-loglevel", "warning", "-nostdin",
            "-rtsp_transport", cam.Transport,
            "-timeout", "5000000",                 // 5 s socket timeout (µs)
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

    /// <summary>Single frame straight from the camera, for testing address and credentials in the admin portal.</summary>
    public static Task<byte[]?> SnapshotAsync(CameraConfig cam) =>
        ProcessRunner.ExecBinaryAsync("ffmpeg", new[] { "-hide_banner", "-loglevel", "error", "-nostdin" }
            .Concat(cam.Kind == CameraKind.Usb
                ? new[] { "-f", "v4l2", "-i", cam.Device }
                : new[] { "-rtsp_transport", cam.Transport, "-timeout", "5000000", "-i", cam.BuildRtspUrl() })
            .Concat(new[]
        {
            "-frames:v", "1", "-vf", "scale=960:-2", "-f", "image2", "-c:v", "mjpeg", "pipe:1"
        }), TimeSpan.FromSeconds(12));

    private void Set(CameraConfig cam, string state, int restarts, string? err) =>
        _status[cam.Id] = new PipelineStatus(cam.Id, cam.Name, state, cam.Device, restarts, err, DateTimeOffset.Now);

    private static async Task Delay(int ms, CancellationToken ct) { try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { } }
}
