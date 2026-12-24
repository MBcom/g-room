# Operations and security

A room PC is signed in to Google accounts, has a camera and a microphone, and hangs in a room that many people use. Treat it like a server.

## Who can do what

| Area | Who has access |
|---|---|
| `/admin/`, `/api/admin/*` | Admin password (HTTP Basic Auth) |
| `/api/meeting/*` (start, end, mute) | The room PC itself, room tablets with a token, admin password |
| `/api/status`, `/api/calendar/*`, `/api/room/*` | The same, plus door signs with a token |
| `/touch/`, `/info/`, `/idle/` | The empty pages are public. Their data comes from the protected API |

Without a paired tablet, the touch controls only work from localhost, which means on the room PC.

## Admin password

The password is in `/etc/g-room/g-room.env` as `GROOM_ADMIN_PASSWORD`. Use a long random one, different for each room. After a change, restart the controller:

```bash
sudo systemctl --user -M g-room@ restart g-room
```

Basic Auth sends the password with every request, and G-Room itself only speaks HTTP. On an untrusted network, use TLS as described below.

## Limit access to the port

Allow port 5080 only from the networks that need it. With `ufw`:

```bash
sudo ufw allow OpenSSH
sudo ufw allow from 192.0.2.0/24 to any port 5080 proto tcp
sudo ufw enable
```

Replace the network with your management network, and add one rule for tablets and door signs.

The DevTools ports of the Chrome windows (9301 and up) only listen on localhost. Every local user can still reach them and control the signed-in browsers, so do not give other people shell access to the room PC.

## Reverse proxy with TLS

> **Run the proxy on another machine.** G-Room trusts requests that come from localhost. A proxy on the room PC makes every visitor look local, and everyone who can reach it could read the bookings and start or end meetings without a password.

An example for nginx on a separate host:

```nginx
server {
    listen 443 ssl;
    server_name room-1.example.com;

    ssl_certificate     /etc/ssl/room-1.crt;
    ssl_certificate_key /etc/ssl/room-1.key;

    location / {
        proxy_pass http://192.0.2.20:5080;
        proxy_set_header Host $host;
    }
}
```

Then allow port 5080 on the room PC only from the proxy. Between proxy and room PC the traffic is still plain HTTP, so keep both in a trusted network. You can add single sign-on in the proxy for `/admin/` and `/api/admin/`.

If the proxy has to run on the room PC, it must ask for a login for **all** paths. Tablets with a token then need that login too.

Tablet addresses contain the token as a query parameter and can end up in the proxy's access log. Restrict who can read it.

## Stored secrets

| What | Where |
|---|---|
| Camera passwords | `/var/lib/g-room/config.json`, readable only by the `g-room` user. The API returns them masked |
| Tablet and door sign tokens | The same file |
| Calendar key | `/var/lib/g-room/service-account.json`. Set mode 600 yourself |
| Google sign-ins | Browser profiles in `/var/lib/g-room/profiles/` |

A backup of `/var/lib/g-room/` contains all of these. Encrypt it. If a room PC is lost, sign the room accounts out of all sessions, revoke the calendar key and change the camera passwords. Consider disk encryption, but note that the PC then needs a way to unlock after a power cut.

## Monitoring

`GET /api/status` reports the state of the room as JSON. From another machine, use the admin password. From the room PC itself, no login is needed:

```bash
curl -fsS http://127.0.0.1:5080/api/status | jq -e '
  .state != "Error"
  and (.audio | startswith("ok"))
  and .calendarError == null
  and all(.browsers[]; .state == "running")'
```

The command fails if one of the conditions is not met, so it can serve as a check in most monitoring systems. Useful fields:

| Field | Watch for |
|---|---|
| `state` | `Error` after a failed start. The reason is in `error` |
| `audio` | Starts with `ok` when the audio chain is complete. `warning` names what is missing |
| `browsers[].state` | `waiting-for-display` means there is no X server, usually because the kiosk session is not running. `message` has the details |
| `cameras[].restarts` | A number that keeps growing means an unstable camera or network |
| `browsers[].restarts` | The same for the Chrome windows |
| `calendarError` | `null` when the last request worked |

The response contains the link of the meeting that is running. Do not make it public.

Monitoring shows that the parts are up, not that Meet can be joined. Run a test meeting regularly, for example after Chrome updates.

## Logs

The admin portal shows recent messages under **Logs**. The full log is in the journal:

```bash
sudo journalctl _SYSTEMD_USER_UNIT=g-room.service -f
```

## Updates

Install security updates for the system and Chrome as on any other PC, outside of meeting hours. How to update G-Room is described under [Upgrade](../../docs/install.md). A restart takes the room back to idle and ends a running meeting.

## Privacy

- Tell people that the room has cameras and microphones, and cover or unplug them if a room is used for confidential talks.
- G-Room does not record. A meeting is recorded only if someone does so in Meet.
- Decide whether the door sign should show titles and organizers. You can turn off both.
