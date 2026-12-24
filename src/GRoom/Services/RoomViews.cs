using GRoom.Config;

namespace GRoom.Services;

/// <summary>What touch panels see of an event. Meet links never leave the server; meetings are started by event id.</summary>
public sealed record TouchEvent(string Id, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, string? Organizer, bool Private,
    bool HasMeet, bool Current, bool Joinable, bool Past);

/// <summary>Title is null when titles are hidden; the page then shows a localized "Busy".</summary>
public sealed record InfoEvent(string? Title, string? Organizer, DateTimeOffset Start, DateTimeOffset End, bool Private, bool Current, bool Past, bool HasMeet);
public sealed record InfoDay(string Date, IReadOnlyList<InfoEvent> Events);
public sealed record RoomInfo(string Room, string Lang, DateTimeOffset Now, string Status, DateTimeOffset? BusyUntil, DateTimeOffset? FreeUntil,
    InfoEvent? Current, InfoEvent? Next, bool InCall, IReadOnlyList<InfoDay> Days, bool CalendarError);

/// <summary>Pure mapping from calendar events to what the different screens may show.</summary>
public static class RoomViews
{
    public static TouchEvent ToTouch(RoomEvent e, DateTimeOffset now, int startMinutesBefore) => new(
        e.Id, e.Title, e.Start, e.End, e.AllDay, e.Organizer, e.Private,
        HasMeet: e.MeetUrl != null,
        Current: now >= e.Start && now < e.End,
        Joinable: e.MeetUrl != null && now >= e.Start.AddMinutes(-startMinutesBefore) && now < e.End,
        Past: now >= e.End);

    public static InfoEvent ToInfo(RoomEvent e, DateTimeOffset now, InfoSettings s) => new(
        e.Private ? GoogleCalendarService.PrivateTitle : s.ShowTitles ? e.Title : null,
        e.Private || !s.ShowOrganizer ? null : e.Organizer,
        e.Start, e.End, e.Private,
        Current: now >= e.Start && now < e.End,
        Past: now >= e.End,
        HasMeet: e.MeetUrl != null);

    /// <param name="calendarError">Only whether there is one: door signs must not display internal error texts.</param>
    public static RoomInfo BuildInfo(RoomConfig cfg, IEnumerable<RoomEvent> source, DateTimeOffset now, int days, bool inCall, bool calendarError)
    {
        var events = source.Where(e => !e.AllDay).OrderBy(e => e.Start).ToList();
        var current = events.FirstOrDefault(e => now >= e.Start && now < e.End);
        var next = events.FirstOrDefault(e => e.Start > now);

        // Merge back-to-back meetings (gaps up to 5 minutes)
        DateTimeOffset? busyUntil = null;
        if (current != null)
        {
            var until = current.End;
            foreach (var e in events.Where(e => e.Start >= current.Start))
            {
                if (e.Start > until.AddMinutes(5)) break;
                if (e.End > until) until = e.End;
            }
            busyUntil = until;
        }
        var today = now.LocalDateTime.Date;
        // "until 09:00" would be misleading when the next booking is tomorrow
        var nextToday = next != null && next.Start.LocalDateTime.Date == today ? next : null;
        var status = current != null || inCall ? "busy" : next != null && next.Start - now <= TimeSpan.FromMinutes(15) ? "soon" : "free";

        return new RoomInfo(cfg.RoomName, cfg.UiLanguage, now, status, busyUntil, current == null ? nextToday?.Start : null,
            current is null ? null : ToInfo(current, now, cfg.Info),
            next is null ? null : ToInfo(next, now, cfg.Info),
            inCall,
            Enumerable.Range(0, days).Select(i => today.AddDays(i)).Select(d => new InfoDay(d.ToString("yyyy-MM-dd"),
                events.Where(e => e.Start.LocalDateTime.Date == d).Select(e => ToInfo(e, now, cfg.Info)).ToList())).ToList(),
            calendarError);
    }
}
