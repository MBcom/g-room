using System.Collections.Concurrent;
using System.Net.Sockets;
using GRoom.Config;
using GRoom.Infrastructure;
using GRoom.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GRoom.Tests;

public sealed class ListLogger<T> : ILogger<T>
{
    public readonly ConcurrentQueue<string> Lines = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel level) => true;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> fmt) => Lines.Enqueue(fmt(state, ex));
}

public class BackoffTests
{
    [Fact]
    public void Doubles_up_to_the_maximum_and_starts_over_after_a_reset()
    {
        var b = new Backoff(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15));
        Assert.Equal(new double[] { 2, 4, 8, 15, 15 }, Enumerable.Range(0, 5).Select(_ => b.Next().TotalSeconds));
        b.Reset();
        Assert.Equal(2, b.Next().TotalSeconds);
    }
}

public class XDisplayTests
{
    [Theory]
    [InlineData(":0", true, 0)]
    [InlineData(" :99.0 ", true, 99)]
    [InlineData("unix:1", true, 1)]
    [InlineData("other-pc:10.0", false, 10)]
    public void Display_names_are_parsed(string name, bool local, int number) => Assert.Equal((local, number), XDisplay.Parse(name));

    [Theory]
    [InlineData("")]
    [InlineData("99")]
    [InlineData(":x")]
    [InlineData(":0/../../etc")]
    public async Task Invalid_names_are_never_available(string name) => Assert.False(await XDisplay.IsAvailableAsync(name));

    [Fact]
    public async Task Only_a_listening_socket_counts_not_a_leftover_file()
    {
        using var dir = new TempDir();
        var path = dir.File("X7");
        Assert.False(await XDisplay.CanConnectAsync(path));
        using (var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            server.Bind(new UnixDomainSocketEndPoint(path));
            server.Listen();
            Assert.True(await XDisplay.CanConnectAsync(path));
        }
        File.WriteAllText(path, "");
        Assert.False(await XDisplay.CanConnectAsync(path));
    }

    [Theory]
    [InlineData(":0,:1", ":0")]   // the setting wins
    [InlineData(":1", ":1")]      // startx took another number
    [InlineData("", null)]
    public async Task Falls_back_to_the_display_of_the_kiosk_session(string running, string? expected)
    {
        var x = new XDisplay(NullLogger<XDisplay>.Instance)
        {
            Probe = d => Task.FromResult(running.Split(',').Contains(d)),
            SessionDisplay = () => ":1"
        };
        Assert.Equal(expected, await x.FindAsync(":0"));
    }

    [Fact]
    public async Task Waits_with_backoff_and_logs_once_for_all_browsers()
    {
        var log = new ListLogger<XDisplay>();
        var delays = new ConcurrentQueue<double>();
        var up = false;
        var release = new TaskCompletionSource();
        var x = new XDisplay(log)
        {
            Probe = _ => Task.FromResult(up),
            SessionDisplay = () => null,
            Delay = (d, _) => { delays.Enqueue(d.TotalSeconds); return delays.Count >= 12 ? release.Task : Task.CompletedTask; }
        };
        var first = x.WaitAsync(":0", null, default);
        var second = x.WaitAsync(":0", null, default);
        Assert.Equal(new double[] { 1, 2, 4, 8, 10, 10 }, delays.Take(6));
        Assert.Single(log.Lines);
        Assert.StartsWith("Waiting for X display :0", log.Lines.First());
        up = true;
        release.SetResult();
        Assert.Equal(new[] { ":0", ":0" }, await Task.WhenAll(first, second));
        Assert.Equal("X display :0 is available", log.Lines.Last());
        Assert.Equal(2, log.Lines.Count);
    }

    [Fact]
    public async Task Waiting_can_be_cancelled()
    {
        var x = new XDisplay(NullLogger<XDisplay>.Instance) { Probe = _ => Task.FromResult(false) };
        using var cts = new CancellationTokenSource();
        var wait = x.WaitAsync(":0", null, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }
}

public sealed class ChromeManagerTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ConfigStore _store;
    private readonly ConcurrentQueue<double> _delays = new();
    private readonly ChromeManager _chrome;
    private volatile bool _displayUp;
    private const int CrashesUntilPause = 10;

    public ChromeManagerTests()
    {
        // Stands in for Chrome: notes its display and crashes like Chrome does without one
        var fake = _dir.File("chrome");
        File.WriteAllText(fake, $"#!/bin/sh\necho \"$DISPLAY\" >> '{_dir.File("starts")}'\nexit 133\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _store = new ConfigStore(_dir.Path);
        _store.Update(c => { c.ChromePath = fake; c.XDisplay = ":42"; c.Screens.RemoveAll(s => s.Role != ScreenRole.Participants); });
        var x = new XDisplay(NullLogger<XDisplay>.Instance)
        {
            Probe = _ => Task.FromResult(_displayUp),
            SessionDisplay = () => null,
            Delay = (_, ct) => Task.Delay(5, ct)
        };
        _chrome = new ChromeManager(_store, NullLogger<ChromeManager>.Instance,
            new AppEnvironment(_dir.Path, "", "admin", null, AppEnvironment.DefaultUrls), x)
        {
            Delay = (d, ct) => { _delays.Enqueue(d.TotalSeconds); return Task.Delay(_delays.Count < CrashesUntilPause ? 0 : Timeout.Infinite, ct); }
        };
    }

    public void Dispose()
    {
        _store.Update(c => c.Screens.Clear());
        _chrome.RestartAllAsync().Wait(); // stops the loop
        _chrome.Dispose();
        _dir.Dispose();
    }

    private async Task<BrowserStatus> Reach(Func<BrowserStatus, bool> condition)
    {
        for (var i = 0; i < 1000 && !_chrome.Status.Any(condition); i++) await Task.Delay(10);
        return Assert.Single(_chrome.Status, s => condition(s));
    }

    [Fact]
    public async Task Without_a_display_chrome_is_not_started_and_joining_fails_at_once()
    {
        await _chrome.RestartAllAsync();
        var status = await Reach(s => s.State == "waiting-for-display");
        await Task.Delay(50); // several probes later
        Assert.Equal(("waiting for X display :42", 0, null), (status.Message, status.Restarts, status.Pid));
        Assert.False(File.Exists(_dir.File("starts")));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _chrome.GetCdpAsync(ScreenRole.Participants, default).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Screen Participants is waiting for X display :42", ex.Message);

        _displayUp = true;
        await Reach(s => s.Restarts > 0);
        Assert.Equal(":42", File.ReadLines(_dir.File("starts")).First());
    }

    [Fact]
    public async Task Repeated_crashes_slow_down_the_restarts()
    {
        _displayUp = true;
        await _chrome.RestartAllAsync();
        var status = await Reach(s => s.Restarts == CrashesUntilPause && s.State == "restarting");
        Assert.Equal(new double[] { 2, 4, 8, 16, 32, 64, 128, 256, 300, 300 }, _delays);
        Assert.Equal("Chrome exited with code 133, next start in 300 s", status.Message);
    }
}
