using System.Collections.Concurrent;
using GRoom.Config;
using GRoom.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace GRoom.Tests;

public sealed class OrchestratorTests : IDisposable
{
    private const string Code = "abc-defg-hij";

    private sealed class FakeMeet : IMeetAutomation
    {
        public Func<JoinOptions, CancellationToken, Task> OnJoin = (_, _) => Task.CompletedTask;
        public MeetState State = new(true, true, true, false, null);
        public readonly ConcurrentQueue<string> Calls = new();
        public async Task JoinAsync(JoinOptions o, CancellationToken ct) { Calls.Enqueue($"join {o.Role} {o.MeetUrl[^12..]}"); await OnJoin(o, ct); }
        public Task<MeetState> GetStateAsync(ScreenRole role, CancellationToken ct) => Task.FromResult(State);
        public Task SetMicAsync(ScreenRole role, bool on, CancellationToken ct) { Calls.Enqueue($"mic {role} {on}"); return Task.CompletedTask; }
        public Task LeaveAsync(ScreenRole role, CancellationToken ct) { Calls.Enqueue($"leave {role}"); return Task.CompletedTask; }
    }

    private readonly TempDir _dir = new();
    private readonly ConfigStore _store;
    private readonly FakeMeet _meet = new();
    private readonly RoomOrchestrator _room;

    public OrchestratorTests()
    {
        _store = new ConfigStore(_dir.Path);
        _room = new RoomOrchestrator(_store, _meet, NullLogger<RoomOrchestrator>.Instance);
    }
    public void Dispose() { _room.Dispose(); _dir.Dispose(); }

    private async Task Reach(RoomState s)
    {
        for (var i = 0; i < 500 && _room.State != s; i++) await Task.Delay(10);
        Assert.Equal(s, _room.State);
    }
    private int Leaves => _meet.Calls.Count(c => c.StartsWith("leave"));

    [Fact]
    public async Task Start_joins_participants_first_and_end_returns_to_idle()
    {
        await _room.StartAsync(Code, "Weekly", null);
        await Reach(RoomState.InCall);
        Assert.Equal(new[] { "join Participants abc-defg-hij", "join Presentation abc-defg-hij" }, _meet.Calls);
        Assert.Equal("Weekly", _room.Current!.Title);
        await _room.EndAsync();
        Assert.Equal((RoomState.Idle, null, 2), (_room.State, _room.Current, Leaves));
    }

    [Fact]
    public async Task Join_uses_the_screen_settings()
    {
        var seen = new List<JoinOptions>();
        _meet.OnJoin = (o, _) => { seen.Add(o); return Task.CompletedTask; };
        _store.Update(c => c.Cameras[1].Enabled = false);
        await _room.StartAsync(Code, null, null);
        await Reach(RoomState.InCall);
        Assert.Equal((true, true, "G-Room Cam 1", "Tiled"), (seen[0].Mic, seen[0].Cam, seen[0].CameraLabel, seen[0].Layout));
        Assert.Equal((false, false, null, "Spotlight"), (seen[1].Mic, seen[1].Cam, seen[1].CameraLabel, seen[1].Layout));
    }

    [Fact]
    public async Task Single_screen_room_only_uses_that_screen()
    {
        _store.Update(c => c.Screens.RemoveAll(s => s.Role != ScreenRole.Participants));
        await _room.StartAsync(Code, null, null);
        await Reach(RoomState.InCall);
        await _room.EndAsync();
        Assert.Equal(new[] { "join Participants abc-defg-hij", "leave Participants" }, _meet.Calls);
    }

    [Fact]
    public async Task Invalid_code_changes_nothing()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _room.StartAsync("https://evil.example", null, null));
        Assert.Equal(RoomState.Idle, _room.State);
        Assert.Empty(_meet.Calls);
    }

    [Fact]
    public async Task Failed_join_reports_the_error_and_the_room_can_start_again()
    {
        _meet.OnJoin = (_, _) => throw new InvalidOperationException("denied");
        await _room.StartAsync(Code, null, null);
        await Reach(RoomState.Error);
        Assert.Equal("denied", _room.LastError);
        _meet.OnJoin = (_, _) => Task.CompletedTask;
        await _room.StartAsync(Code, null, null);
        await Reach(RoomState.InCall);
        Assert.Null(_room.LastError);
    }

    [Fact]
    public async Task Cancelling_a_pending_join_ends_idle_not_in_error()
    {
        _meet.OnJoin = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        await _room.StartAsync(Code, null, null);
        Assert.Equal(RoomState.Starting, _room.State);
        await _room.EndAsync();
        await Task.Delay(50); // a late failure of the join must not flip the state
        Assert.Equal((RoomState.Idle, null), (_room.State, _room.LastError));
    }

    [Fact]
    public async Task A_new_meeting_replaces_a_pending_one()
    {
        _meet.OnJoin = (o, ct) => o.MeetUrl.EndsWith(Code) ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
        await _room.StartAsync(Code, "first", null);
        await _room.StartAsync("xyz-abcd-efg", "second", null);
        await Reach(RoomState.InCall);
        Assert.Equal("second", _room.Current!.Title);
        Assert.Equal(2, Leaves);
    }

    [Fact]
    public async Task Mic_toggle_only_works_in_a_call()
    {
        Assert.False(await _room.ToggleMicAsync());
        Assert.Empty(_meet.Calls);
        await _room.StartAsync(Code, null, null);
        await Reach(RoomState.InCall);
        Assert.True(await _room.ToggleMicAsync());
        Assert.False(await _room.ToggleMicAsync());
        Assert.Equal(new[] { "mic Participants False", "mic Participants True" }, _meet.Calls.Skip(2));
    }

    [Fact]
    public async Task Monitor_leaves_after_grace_period()
    {
        var end = DateTimeOffset.Now.AddHours(1);
        await _room.StartAsync(Code, null, end);
        await Reach(RoomState.InCall);
        await _room.MonitorAsync(end.AddMinutes(10), default);
        Assert.Equal(RoomState.InCall, _room.State);
        await _room.MonitorAsync(end.AddMinutes(10).AddSeconds(1), default);
        Assert.Equal(RoomState.Idle, _room.State);
    }

    [Fact]
    public async Task Monitor_tolerates_short_glitches_but_leaves_when_the_host_ended()
    {
        await _room.StartAsync(Code, null, null);
        await Reach(RoomState.InCall);
        var now = DateTimeOffset.Now;
        _meet.State = new(false, false, false, false, null);
        await _room.MonitorAsync(now, default);
        await _room.MonitorAsync(now, default);
        _meet.State = new(true, false, true, false, null);
        await _room.MonitorAsync(now, default);
        Assert.Equal((RoomState.InCall, true), (_room.State, _room.MicMuted));
        _meet.State = new(false, false, false, true, null);
        await _room.MonitorAsync(now, default);
        Assert.Equal(RoomState.Idle, _room.State);
    }

    [Fact]
    public async Task Test_meeting_leaves_by_itself()
    {
        await _room.StartAsync(Code, null, null, TimeSpan.FromSeconds(60));
        await Reach(RoomState.InCall);
        await _room.MonitorAsync(DateTimeOffset.Now.AddSeconds(30), default);
        Assert.Equal(RoomState.InCall, _room.State);
        await _room.MonitorAsync(DateTimeOffset.Now.AddSeconds(61), default);
        Assert.Equal(RoomState.Idle, _room.State);
    }
}
