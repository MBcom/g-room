using MeetRoom.Config;

namespace MeetRoom.Services;

public enum RoomState { Idle, Starting, InCall, Ending, Error }

public sealed record ActiveMeeting(string Url, string Title, DateTimeOffset StartedAt, DateTimeOffset? ScheduledEnd);

/// <summary>Zentrale Ablaufsteuerung: Meeting starten (beide Browser), überwachen, beenden.</summary>
public sealed class RoomOrchestrator(ConfigStore store, MeetAutomation meet, ILogger<RoomOrchestrator> log) : BackgroundService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _startCts;

    public RoomState State { get; private set; } = RoomState.Idle;
    public ActiveMeeting? Current { get; private set; }
    public string? LastError { get; private set; }
    public bool MicMuted { get; private set; }

    private static readonly ScreenRole[] MeetRoles = { ScreenRole.Participants, ScreenRole.Presentation };

    public async Task StartAsync(string meetUrl, string? title, DateTimeOffset? scheduledEnd)
    {
        var url = MeetAutomation.NormalizeMeetUrl(meetUrl) ?? throw new ArgumentException("Kein gültiger Google-Meet-Link oder -Code");

        if (State is RoomState.InCall or RoomState.Starting) await EndAsync();
        await _gate.WaitAsync();
        try
        {
            State = RoomState.Starting;
            Current = new ActiveMeeting(url, title ?? "Ad-hoc-Meeting", DateTimeOffset.Now, scheduledEnd);
            LastError = null;
            MicMuted = false;
            _startCts = new CancellationTokenSource(TimeSpan.FromSeconds(store.Current.Meet.AdmissionTimeoutSeconds + 90));
        }
        finally { _gate.Release(); }

        // Join läuft im Hintergrund, Touch-UI pollt den Status
        _ = Task.Run(async () =>
        {
            var ct = _startCts!.Token;
            try
            {
                var cfg = store.Current;
                // Teilnehmer-Instanz zuerst (Haupt-Audio), dann Präsentation
                foreach (var role in MeetRoles)
                {
                    var sc = cfg.Screens.FirstOrDefault(s => s.Role == role);
                    if (sc is null) continue;
                    var cam = cfg.Cameras.FirstOrDefault(c => c.Id == sc.CameraId && c.Enabled);
                    var layout = role == ScreenRole.Participants ? cfg.Meet.ParticipantsLayout : cfg.Meet.PresentationLayout;
                    await meet.JoinAsync(new JoinOptions(role, url, sc.MicEnabled, cam != null, cam?.Label, layout), ct);
                }
                State = RoomState.InCall;
                log.LogInformation("Meeting läuft: {Title}", Current?.Title);
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested && State == RoomState.Ending) return;
                LastError = ex.Message;
                log.LogError("Start fehlgeschlagen: {Msg}", ex.Message);
                State = RoomState.Error;
                foreach (var r in MeetRoles) await meet.LeaveAsync(r, CancellationToken.None);
                Current = null;
            }
        });
    }

    public async Task EndAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (State == RoomState.Idle) return;
            State = RoomState.Ending;
            _startCts?.Cancel();
            await Task.WhenAll(MeetRoles.Select(r => meet.LeaveAsync(r, CancellationToken.None)));
            log.LogInformation("Meeting beendet: {Title}", Current?.Title);
            Current = null;
            State = RoomState.Idle;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> ToggleMicAsync()
    {
        if (State != RoomState.InCall) return MicMuted;
        MicMuted = !MicMuted;
        await meet.SetMicAsync(ScreenRole.Participants, !MicMuted, CancellationToken.None);
        return MicMuted;
    }

    /// <summary>Überwachung: Meeting vom Host beendet? Termin + Karenz abgelaufen? → aufräumen.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int notInCall = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(5000, stoppingToken); } catch (OperationCanceledException) { break; }
            if (State != RoomState.InCall || Current is null) { notInCall = 0; continue; }
            try
            {
                var st = await meet.GetStateAsync(ScreenRole.Participants, stoppingToken);
                MicMuted = !st.MicOn;
                notInCall = st.InCall ? 0 : notInCall + 1;
                if (notInCall >= 3 || st.Ended)
                {
                    log.LogInformation("Raum ist nicht mehr im Call – räume auf");
                    await EndAsync();
                    continue;
                }
                var grace = store.Current.Meet.AutoLeaveMinutesAfterEnd;
                if (Current.ScheduledEnd is { } end && grace > 0 && DateTimeOffset.Now > end.AddMinutes(grace))
                {
                    log.LogInformation("Terminende + {Min} min erreicht – verlasse Meeting", grace);
                    await EndAsync();
                }
            }
            catch (Exception ex) { log.LogDebug(ex, "Monitor"); }
        }
    }
}
