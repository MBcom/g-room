using GRoom.Config;

namespace GRoom.Services;

public enum RoomState { Idle, Starting, InCall, Ending, Error }

public sealed record ActiveMeeting(string Url, string Title, DateTimeOffset StartedAt, DateTimeOffset? ScheduledEnd, TimeSpan? LeaveAfter = null, bool Private = false)
{
    public DateTimeOffset? LeaveAt { get; init; }
}

/// <summary>Central control flow: start a meeting on both browsers, watch it, clean up.</summary>
public sealed class RoomOrchestrator(ConfigStore store, IMeetAutomation meet, ILogger<RoomOrchestrator> log) : BackgroundService
{
    private sealed class Session : IDisposable
    {
        public required CancellationTokenSource Cts;
        public Task Join = Task.CompletedTask;
        public volatile bool StopRequested;
        public void Dispose() => Cts.Dispose();
    }

    private static readonly ScreenRole[] MeetRoles = { ScreenRole.Participants, ScreenRole.Presentation };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Session? _session;
    private int _notInCall;

    public RoomState State { get; private set; } = RoomState.Idle;
    public ActiveMeeting? Current { get; private set; }
    public string? LastError { get; private set; }
    public bool MicMuted { get; private set; }

    /// <summary>Returns once the join has been kicked off; clients poll the state.</summary>
    public async Task StartAsync(string? meetUrl, string? title, DateTimeOffset? scheduledEnd, TimeSpan? leaveAfter = null, bool isPrivate = false)
    {
        var url = MeetAutomation.NormalizeMeetUrl(meetUrl) ?? throw new ArgumentException("Not a valid Google Meet link or code");
        await _gate.WaitAsync();
        try
        {
            await StopSessionAsync();
            var session = new Session { Cts = new CancellationTokenSource(TimeSpan.FromSeconds(store.Current.Meet.AdmissionTimeoutSeconds + 90)) };
            LastError = null;
            MicMuted = false;
            _notInCall = 0;
            Current = new ActiveMeeting(url, title ?? "Ad-hoc meeting", DateTimeOffset.Now, scheduledEnd, leaveAfter, isPrivate);
            State = RoomState.Starting;
            _session = session;
            session.Join = Task.Run(() => JoinAsync(session, Current));
        }
        finally { _gate.Release(); }
    }

    public async Task EndAsync()
    {
        await _gate.WaitAsync();
        try { await StopSessionAsync(); }
        finally { _gate.Release(); }
    }

    private async Task JoinAsync(Session session, ActiveMeeting meeting)
    {
        var ct = session.Cts.Token;
        try
        {
            var cfg = store.Current;
            // Participants instance first (it carries the audio), then presentation
            foreach (var role in MeetRoles)
            {
                var sc = cfg.Screens.FirstOrDefault(s => s.Role == role);
                if (sc is null) continue;
                var cam = cfg.Cameras.FirstOrDefault(c => c.Id == sc.CameraId && c.Enabled);
                var layout = role == ScreenRole.Participants ? cfg.Meet.ParticipantsLayout : cfg.Meet.PresentationLayout;
                await meet.JoinAsync(new JoinOptions(role, meeting.Url, sc.MicEnabled, cam != null, cam?.Label, layout), ct);
            }
            ct.ThrowIfCancellationRequested();
            Current = meeting with { LeaveAt = DateTimeOffset.Now + meeting.LeaveAfter };
            State = RoomState.InCall;
            log.LogInformation("In meeting: {Title}", meeting.Title);
        }
        catch (Exception ex)
        {
            if (session.StopRequested) return; // StopSessionAsync cleans up
            LastError = ct.IsCancellationRequested ? "Timed out while joining the meeting" : ex.Message;
            log.LogError("Could not start meeting: {Msg}", LastError);
            State = RoomState.Error;
            await LeaveAllAsync();
            Current = null;
        }
    }

    /// <summary>Caller holds the gate. Waits for a running join so it cannot overwrite the state afterwards.</summary>
    private async Task StopSessionAsync()
    {
        if (_session is not { } session) { State = RoomState.Idle; return; }
        var title = Current?.Title;
        var alreadyLeft = State == RoomState.Error;
        session.StopRequested = true;
        if (!alreadyLeft) State = RoomState.Ending;
        session.Cts.Cancel();
        await session.Join;
        if (!alreadyLeft)
        {
            await LeaveAllAsync();
            log.LogInformation("Meeting ended: {Title}", title);
        }
        _session = null;
        session.Dispose();
        Current = null;
        State = RoomState.Idle;
    }

    private Task LeaveAllAsync()
    {
        var screens = store.Current.Screens;
        return Task.WhenAll(MeetRoles.Where(r => screens.Any(s => s.Role == r)).Select(async r =>
        {
            try { await meet.LeaveAsync(r, CancellationToken.None); }
            catch (Exception ex) { log.LogWarning("[{Role}] Leaving failed: {Msg}", r, ex.Message); }
        }));
    }

    public async Task<bool> ToggleMicAsync()
    {
        if (State != RoomState.InCall) return MicMuted;
        var mute = !MicMuted;
        await meet.SetMicAsync(ScreenRole.Participants, !mute, CancellationToken.None);
        return MicMuted = mute;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(5000, stoppingToken); } catch (OperationCanceledException) { break; }
            try { await MonitorAsync(DateTimeOffset.Now, stoppingToken); }
            catch (Exception ex) { log.LogDebug(ex, "Monitor"); }
        }
    }

    /// <summary>One watchdog tick: host ended the meeting, test run over, or scheduled end plus grace period passed?</summary>
    internal async Task MonitorAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (State != RoomState.InCall || Current is not { } meeting) return;

        var grace = store.Current.Meet.AutoLeaveMinutesAfterEnd;
        string? reason = null;
        if (meeting.LeaveAt is { } at && now >= at) reason = "Test meeting is over";
        else if (meeting.ScheduledEnd is { } end && grace > 0 && now > end.AddMinutes(grace)) reason = $"Scheduled end + {grace} min reached";
        else
        {
            var st = await meet.GetStateAsync(ScreenRole.Participants, ct);
            if (st.InCall) { MicMuted = !st.MicOn; _notInCall = 0; }
            else _notInCall++;
            if ((st.Ended && !st.InCall) || _notInCall >= 3) reason = "Room is no longer in the call";
        }
        // Another meeting may have been started while we were asking the browser
        if (reason is null || State != RoomState.InCall || !ReferenceEquals(Current, meeting)) return;
        log.LogInformation("{Reason}, leaving", reason);
        await EndAsync();
    }
}
