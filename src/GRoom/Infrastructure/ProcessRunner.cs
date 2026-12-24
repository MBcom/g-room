using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace GRoom.Infrastructure;

public static partial class ProcessRunner
{
    /// <summary>ffmpeg prints full RTSP URLs in its errors; credentials must not end up in logs or the status API.</summary>
    public static string Redact(string line) => UrlCredentials().Replace(line, "://***@");

    // Greedy up to the last @ before whitespace or a quote, because a hand-written password may contain "/" or "@"
    [GeneratedRegex(@"://[^\s'""]*@")]
    private static partial Regex UrlCredentials();

    /// <summary>Runs a process, forwards stdout/stderr line by line and kills the process tree on cancellation.</summary>
    public static async Task<int> RunAsync(ProcessStartInfo psi, Action<string>? onLine, CancellationToken ct, Action<Process>? onStarted = null)
    {
        psi.RedirectStandardError = true;
        psi.RedirectStandardOutput = true;
        psi.UseShellExecute = false;
        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) onLine?.Invoke(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) onLine?.Invoke(e.Data); };
        p.Start();
        onStarted?.Invoke(p);
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
        await p.WaitForExitAsync(CancellationToken.None);
        return p.ExitCode;
    }

    /// <summary>Short command with captured output (pactl, xrandr, ...).</summary>
    public static async Task<(int Exit, string Out)> ExecAsync(string file, IEnumerable<string> args, TimeSpan? timeout = null, IDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(file);
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        var sb = new StringBuilder();
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        try
        {
            var code = await RunAsync(psi, l => { lock (sb) sb.AppendLine(l); }, cts.Token);
            return (code, sb.ToString());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, ex.Message);
        }
    }

    public static async Task<byte[]?> ExecBinaryAsync(string file, IEnumerable<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi)!; }
        catch (System.ComponentModel.Win32Exception) { return null; }
        using var _ = p;
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var errTask = p.StandardError.ReadToEndAsync();
            await p.StandardOutput.BaseStream.CopyToAsync(ms, cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0 && ms.Length > 0 ? ms.ToArray() : null;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            return null;
        }
    }
}
