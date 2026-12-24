using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GRoom.Infrastructure;

/// <summary>
/// Minimal Chrome DevTools Protocol client (no Playwright/Puppeteer).
/// Chrome runs without automation flags, so Google sign-in and Meet behave like in a normal browser.
/// </summary>
public sealed class CdpClient : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _nextId;
    private Task? _recvLoop;

    public bool IsOpen => _ws.State == WebSocketState.Open;
    public event Action<string, JsonElement>? EventReceived;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>Connects to the first "page" target of the Chrome instance on the debug port.</summary>
    public static async Task<CdpClient> ConnectToPageAsync(int port, CancellationToken ct)
    {
        var list = await Http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct);
        var targets = JsonNode.Parse(list)!.AsArray();
        var page = targets.FirstOrDefault(t => (string?)t!["type"] == "page" && !((string?)t["url"] ?? "").StartsWith("devtools://"));
        string wsUrl;
        if (page is null)
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{port}/json/new?about:blank");
            var resp = await Http.SendAsync(req, ct);
            wsUrl = (string)JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))!["webSocketDebuggerUrl"]!;
        }
        else wsUrl = (string)page["webSocketDebuggerUrl"]!;

        var c = new CdpClient();
        c._ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        try { await c._ws.ConnectAsync(new Uri(wsUrl), ct); }
        catch { await c.DisposeAsync(); throw; }
        c._recvLoop = Task.Run(c.ReceiveLoop);
        return c;
    }

    public async Task<JsonElement> SendAsync(string method, object? @params = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = @params ?? new { } });
        try
        {
            await _sendLock.WaitAsync(ct);
            try { await _ws.SendAsync(payload, WebSocketMessageType.Text, true, ct); }
            finally { _sendLock.Release(); }
        }
        catch { _pending.TryRemove(id, out _); throw; }

        using var tcts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        tcts.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        using var reg = tcts.Token.Register(() => tcs.TrySetException(new TimeoutException($"CDP {method} timeout")));
        try { return await tcs.Task; }
        finally { _pending.TryRemove(id, out _); }
    }

    /// <summary>Runtime.evaluate with awaitPromise/returnByValue. Throws on JS exceptions.</summary>
    public async Task<JsonElement> EvaluateAsync(string expression, CancellationToken ct = default)
    {
        var r = await SendAsync("Runtime.evaluate", new { expression, awaitPromise = true, returnByValue = true, userGesture = true }, ct: ct);
        if (r.TryGetProperty("exceptionDetails", out var ex))
            throw new InvalidOperationException("JS: " + (ex.TryGetProperty("exception", out var e) && e.TryGetProperty("description", out var d) ? d.GetString() : ex.ToString()));
        return r.GetProperty("result").TryGetProperty("value", out var v) ? v.Clone() : default;
    }

    public Task NavigateAsync(string url, CancellationToken ct = default) => SendAsync("Page.navigate", new { url }, ct: ct);

    public async Task<string> AddInitScriptAsync(string source, CancellationToken ct = default)
    {
        var r = await SendAsync("Page.addScriptToEvaluateOnNewDocument", new { source }, ct: ct);
        return r.GetProperty("identifier").GetString()!;
    }

    private async Task ReceiveLoop()
    {
        var buf = new byte[1 << 16];
        using var ms = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await _ws.ReceiveAsync(buf, _cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                using var doc = JsonDocument.Parse(ms.ToArray());
                var root = doc.RootElement;
                if (root.TryGetProperty("id", out var idEl) && _pending.TryGetValue(idEl.GetInt32(), out var tcs))
                {
                    if (root.TryGetProperty("error", out var err)) tcs.TrySetException(new InvalidOperationException("CDP: " + err));
                    else tcs.TrySetResult(root.TryGetProperty("result", out var r) ? r.Clone() : default);
                }
                else if (root.TryGetProperty("method", out var m))
                {
                    EventReceived?.Invoke(m.GetString()!, root.TryGetProperty("params", out var p) ? p.Clone() : default);
                }
            }
        }
        catch { /* connection lost, the caller reconnects */ }
        finally
        {
            foreach (var kv in _pending) kv.Value.TrySetException(new WebSocketException("CDP disconnected"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { if (_ws.State == WebSocketState.Open) await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
        _ws.Dispose();
        if (_recvLoop != null) try { await _recvLoop; } catch { }
    }
}
