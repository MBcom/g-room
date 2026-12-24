# API reference

G-Room has a small HTTP API on port 5080. Its own pages use it, and you can use it for monitoring or home-made panels. It has no version number yet and can change between releases.

## Authentication

A request is accepted in one of these ways:

- **Admin:** HTTP Basic Auth with the admin user and password. Works everywhere.
- **Panel token:** header `X-Room-Token: <token>` or query parameter `?token=<token>`. Create tokens in the admin portal.
- **Local:** requests from the room PC itself need no login, except for `/api/admin/*`.

| Paths | Local | Room tablet token | Door sign token | Admin |
|---|---|---|---|---|
| `/api/status`, `/api/calendar/*`, `/api/room/*` | yes | yes | yes | yes |
| `/api/meeting/*` | yes | yes | no | yes |
| `/api/admin/*` | no | no | no | yes |

Everything else gets `401`. Invalid input gets `400` with `{"error": "..."}`.

## Status and calendar

### GET /api/status

The state of the room and its parts. Shortened example:

```json
{
  "room": "Room 1",
  "state": "InCall",
  "meeting": { "url": "https://meet.google.com/abc-defg-hij", "title": "Sprint review", "startedAt": "…", "scheduledEnd": "…" },
  "error": null,
  "micMuted": false,
  "cameras": [{ "id": "cam1", "name": "Front", "state": "…", "device": "/dev/video10", "restarts": 0, "lastError": null, "since": "…" }],
  "browsers": [{ "role": "Participants", "state": "running", "pid": 1234, "restarts": 0, "loginMode": false, "message": null }],
  "audio": "ok …",
  "calendarError": null,
  "now": "…"
}
```

`state` is one of `Idle`, `Starting`, `InCall`, `Ending`, `Error`. The state of a camera is a text for display, so do not build logic on it.

The state of a browser is `starting`, `waiting-for-display`, `running`, `restarting` or `stopped`. `message` says why it is not running, for example `waiting for X display :0`.

`audio` starts with `ok`, `warning` (works, but something is missing), `waiting` (PipeWire is not running yet), `error` or, right after the start, `init`.

### GET /api/calendar/today

Today's bookings as an array. Each has `id`, `title`, `start`, `end`, `allDay`, `organizer`, `private`, `hasMeet`, `current`, `joinable` and `past`. Meet links are left out: `hasMeet` tells you whether there is one, and meetings are started by ID.

`?force=true` skips the one-minute cache.

### GET /api/room/info

The data for the door sign. `?days=` sets the number of days (1 to 14).

| Field | Meaning |
|---|---|
| `room`, `now` | Room name and current time |
| `status` | `free`, `soon` (next booking within 15 minutes) or `busy` |
| `busyUntil` | End of the current booking, including bookings that follow directly |
| `freeUntil` | Start of the next booking, if the room is free |
| `current`, `next` | The bookings, or `null` |
| `inCall` | Whether the room is in a video call |
| `days` | List of `date` and `events` |
| `calendarError` | Last calendar error, or `null` |

Titles and organizers follow the privacy settings for the door sign. All-day bookings are left out.

## Meeting control

### POST /api/meeting/start

Start a booking by its ID, or any meeting by its code:

```bash
curl -u admin -H 'Content-Type: application/json' \
  -d '{"code": "abc-defg-hij"}' http://room-1:5080/api/meeting/start
```

| Field | Meaning |
|---|---|
| `eventId` | ID from `/api/calendar/today`. Only bookings of today with a Meet link |
| `code` | Meet code, with or without hyphens, or a `https://meet.google.com/` link. Other addresses are rejected |

The answer comes at once with the state `Starting`. Joining goes on in the background, so poll `/api/status`. If a meeting is already running, it is ended first.

### POST /api/meeting/end

Leaves the meeting on both displays.

### POST /api/meeting/mic/toggle

Mutes or unmutes the room and returns `{"muted": true}` or `{"muted": false}`. Outside a meeting nothing changes.

## Administration

All of these need the admin login.

| Method and path | Purpose |
|---|---|
| `GET /api/admin/config` | Complete configuration. Camera passwords are masked, panel tokens are not |
| `PUT /api/admin/config` | Replace the configuration. Send the complete object. Masked passwords are kept. CDP ports and camera devices must be unique |
| `POST /api/admin/apply` | End the meeting and restart services. `?part=audio`, `video` or `browsers` limits it |
| `POST /api/admin/screens/{role}/login?enable=true` | Open login mode for `Participants` or `Presentation`. `enable=false` returns to kiosk mode |
| `GET /api/admin/cameras/{id}/snapshot` | One JPEG image straight from the camera |
| `GET /api/admin/devices` | Audio sources and sinks, video devices and monitors |
| `GET /api/admin/selectors` | Current [Meet selectors](meet-selectors.md) |
| `PUT /api/admin/selectors` | Replace the selectors. Must be valid JSON |
| `POST /api/admin/panels` | Create a panel from `{"name": "Table", "kind": "Touch"}` or kind `Info`. Returns the panel with its token and address |
| `DELETE /api/admin/panels/{id}` | Remove a panel and block its token |
| `GET /api/admin/logs` | Recent log messages |
| `POST /api/admin/calendar/test` | Query the calendar now. Returns `count` and `error` |

A changed configuration is saved immediately, but audio, cameras and browsers only use it after `apply`.

## Pages

| Path | Page |
|---|---|
| `/` | Redirects to `/touch/` |
| `/touch/` | Touch controls |
| `/info/` | Door sign |
| `/idle/` | Idle screen of the Meet displays |
| `/admin/` | Admin portal |
