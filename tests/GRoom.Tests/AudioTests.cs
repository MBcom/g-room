using GRoom.Config;
using GRoom.Services;

namespace GRoom.Tests;

public sealed class AudioTests : IDisposable
{
    /// <summary>Behaves like pipewire-pulse: modules load at once, their devices show up a few queries later.</summary>
    private sealed class FakeServer
    {
        public bool Up = true, SessionManager = true, DevicesAppear = true;
        public int Lag = 3;
        public string DefaultSink = "auto_null", DefaultSource = "";
        public readonly List<string> Sinks = new(), Sources = new(), Modules = new();
        private readonly List<(string Kind, string Name, int Lag)> _pending = new();
        public int Builds;

        public Task<(int, string)> Run(string[] a) => Task.FromResult(Handle(a));
        private (int, string) Handle(string[] a)
        {
            if (!Up) return (1, "Connection failure: Connection refused");
            string? Arg(string key) => a.FirstOrDefault(x => x.StartsWith(key + "="))?[(key.Length + 1)..];
            switch (a[0])
            {
                case "list" when a[1] == "short":
                    for (var i = _pending.Count - 1; i >= 0; i--)
                    {
                        var (kind, name, lag) = _pending[i];
                        if (lag > 0) { _pending[i] = (kind, name, lag - 1); continue; }
                        (kind == "sinks" ? Sinks : Sources).Add(name);
                        _pending.RemoveAt(i);
                    }
                    return (0, string.Join('\n', (a[2] == "sinks" ? Sinks : Sources).Select((n, i) => $"{i}\t{n}\tPipeWire\tIDLE")));
                case "list":
                    return (0, string.Join('\n', Modules.Select((m, i) => $"{i}\t{m}")));
                case "unload-module":
                    return (0, "");
                case "load-module":
                    Modules.Add(string.Join(' ', a.Skip(1)));
                    if (a[1] == "module-null-sink") Builds++;
                    if (!DevicesAppear) return (0, "1");
                    if (Arg("sink_name") is { } sink) _pending.Add(("sinks", sink, Lag));
                    if (Arg("source_name") is { } source) _pending.Add(("sources", source, Lag));
                    return (0, "1");
                case "get-default-sink": return (0, DefaultSink + "\n");
                case "set-default-sink" or "set-default-source":
                    var sinkKind = a[0] == "set-default-sink";
                    if (!SessionManager || !(sinkKind ? Sinks : Sources).Contains(a[1])) return (1, "Failure: No such entity");
                    if (sinkKind) DefaultSink = a[1]; else DefaultSource = a[1];
                    return (0, "");
                case "get-sink-volume": return (0, "Volume: mono: 39322 /  60% / -13.31 dB");
                default: return (0, "");
            }
        }
    }

    private readonly TempDir _dir = new();
    private readonly ConfigStore _store;
    private readonly FakeServer _server = new();
    private readonly ListLogger<AudioService> _log = new();
    private readonly AudioService _audio;

    public AudioTests()
    {
        _store = new ConfigStore(_dir.Path);
        _audio = new AudioService(_store, _log) { RunPactl = _server.Run, Delay = (_, _) => Task.CompletedTask };
    }
    public void Dispose() { _audio.Dispose(); _dir.Dispose(); }

    private void AddHardware()
    {
        _server.Sinks.Add("usb_speaker");
        _server.Sources.Add("usb_mic");
        _server.DefaultSink = "usb_speaker";
        _store.Update(c => c.Audio.Inputs[0].PulseSource = "usb_mic");
    }

    [Theory]
    [InlineData(true, "groom_speaker")]
    [InlineData(false, "usb_speaker")]
    public async Task Devices_are_only_made_default_once_they_exist(bool echoCancel, string defaultSink)
    {
        AddHardware();
        _store.Update(c => c.Audio.EchoCancel = echoCancel);
        await _audio.ApplyAsync();
        Assert.Equal($"ok (1 of 1 inputs, echo cancellation {(echoCancel ? "on" : "off")})", _audio.State);
        Assert.Equal((AudioService.MicSource, defaultSink, 60), (_server.DefaultSource, _server.DefaultSink, _audio.VolumePercent));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_audio_hardware_the_chain_is_up_and_says_what_is_missing(bool echoCancel)
    {
        _store.Update(c => c.Audio.EchoCancel = echoCancel);
        await _audio.ApplyAsync();
        Assert.Equal($"warning (0 of 1 inputs, echo cancellation {(echoCancel ? "on" : "off")}, microphone missing, no speakers found)", _audio.State);
        Assert.Equal(AudioService.MicSource, _server.DefaultSource);
        Assert.DoesNotContain(_server.Modules, m => m.Contains("auto_null"));
    }

    [Fact]
    public async Task An_unplugged_microphone_is_reported_but_connects_later()
    {
        AddHardware();
        _server.Sources.Clear();
        await _audio.ApplyAsync();
        Assert.Equal("warning (0 of 1 inputs, echo cancellation on, microphone missing)", _audio.State);
        Assert.Contains(_server.Modules, m => m.StartsWith("module-loopback source=usb_mic"));
    }

    [Fact]
    public async Task Waits_for_the_sound_server_and_logs_it_once()
    {
        AddHardware();
        _server.Up = false;
        await _audio.ApplyAsync();
        await _audio.AttemptAsync(rebuild: false);
        Assert.Equal("waiting for the sound server (PipeWire)", _audio.State);
        Assert.Single(_log.Lines);
        _server.Up = true;
        await _audio.AttemptAsync(rebuild: false);
        Assert.StartsWith("ok", _audio.State);
    }

    [Fact]
    public async Task A_missing_session_manager_does_not_tear_down_the_chain_again()
    {
        AddHardware();
        _server.SessionManager = false;
        await _audio.ApplyAsync();
        await _audio.AttemptAsync(rebuild: false);
        Assert.Equal("warning (1 of 1 inputs, echo cancellation on, default speakers and default microphone not set yet)", _audio.State);
        _server.SessionManager = true;
        await _audio.AttemptAsync(rebuild: false);
        Assert.StartsWith("ok", _audio.State);
        Assert.Equal(1, _server.Builds);
    }

    [Fact]
    public async Task Devices_that_never_appear_are_reported_and_retried()
    {
        AddHardware();
        _server.DevicesAppear = false;
        await _audio.ApplyAsync();
        Assert.Equal("error: groom_mix is not in the list of audio sinks (retrying)", _audio.State);
        _server.DevicesAppear = true;
        await _audio.AttemptAsync(rebuild: false);
        Assert.StartsWith("ok", _audio.State);
    }

    [Fact]
    public async Task The_service_retries_by_itself()
    {
        AddHardware();
        _server.Up = false;
        await _audio.StartAsync(default);
        for (var i = 0; i < 200 && !_audio.State.StartsWith("waiting"); i++) await Task.Delay(10);
        _server.Up = true;
        for (var i = 0; i < 500 && !_audio.State.StartsWith("ok"); i++) await Task.Delay(10); // first retry after 1 s
        Assert.StartsWith("ok", _audio.State);
        await _audio.StopAsync(default);
    }

    [Fact]
    public void Short_lists_are_parsed() =>
        Assert.Equal(new[] { "auto_null", "groom_mix" }, AudioService.ParseNames("33\tauto_null\tPipeWire\tfloat32le 2ch 48000Hz\tSUSPENDED\n52\tgroom_mix\tPipeWire\tIDLE\n"));
}
