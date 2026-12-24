using System.Diagnostics;
using System.Text;

namespace MeetRoom.Infrastructure;

public static class ProcessRunner
{
    /// <summary>Startet einen Prozess, leitet stdout/stderr zeilenweise weiter und beendet ihn bei Cancel (SIGTERM-artig via Kill(tree)).</summary>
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

    /// <summary>Kurzer Befehl mit Ergebnis (pactl, xrandr, ...).</summary>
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
        using var p = Process.Start(psi)!;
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
