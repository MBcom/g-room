# G-Room

G-Room turns a Linux PC, ordinary monitors and IP or USB cameras into a Google Meet room system. It is self-hosted and drives regular Chrome windows in kiosk mode, so you do not need Google Meet hardware or its license.

![Touch controls](docs/screenshots/touch.png)

| Participants display, idle | Presentation display, idle |
|---|---|
| ![Participants display](docs/screenshots/idle-participants.png) | ![Presentation display](docs/screenshots/idle-presentation.png) |

| Admin portal | Door sign |
|---|---|
| ![Admin portal](docs/screenshots/admin.png) | <img src="docs/screenshots/info.png" alt="Door sign" width="300"> |

## Features

- **Up to three displays plus tablets:** participants (camera 1, microphone, sound), presentation (camera 2, muted) and touch controls. Small rooms work with one display and a tablet.
- **Room calendar:** today's meetings with a Start button, or join with a Meet code. Private meetings only show as "Private meeting".
- **Door sign:** shows whether the room is free or busy and what comes next, in portrait or landscape.
- **IP cameras as webcams:** RTSP streams go through ffmpeg into virtual cameras. If a camera drops out, a placeholder image keeps it alive in Meet until it reconnects. USB cameras work directly.
- **Room audio:** PipeWire mixes USB, Dante AVIO and AES67/RTP microphones into one source, with optional echo cancellation.
- **Admin portal:** guided setup, camera test images, microphone level, test meetings, status and logs.
- **Cleans up after itself:** leaves when the host ends the meeting or after the scheduled end, and restarts crashed browsers.
- **Works offline up to Meet itself:** all pages, including fonts, are served locally. Displays are available in English and German.

## Architecture

```mermaid
flowchart LR
  cam1[Camera 1] -- RTSP --> ff1[ffmpeg] --> v1["/dev/video10"] --> A
  cam2[Camera 2] -- RTSP --> ff2[ffmpeg] --> v2["/dev/video11"] --> B
  mics[Microphones] --> pw["PipeWire mix + echo cancellation"] --> A
  A["Chrome A: participants"] --> m1[Display 1]
  A --> spk[Speakers]
  B["Chrome B: presentation, muted"] --> m2[Display 2]
  C["Chrome C: touch controls"] --> m3[Touch display 3]
  app["G-Room (.NET 8), port 5080"] -- DevTools protocol --> A & B & C
  cal[Google Calendar API] --> app
  tab["Room tablets and door signs"] -- HTTP + device token --> app
```

| Part | How it works |
|---|---|
| Browsers | One Chrome process per display with its own profile and debug port, started without automation flags so that Google sign-in works normally. |
| Meet control | A small DevTools protocol client runs `Assets/meet-agent.js` in the Meet page: dismiss dialogs, set microphone and camera, join, choose the layout, leave. |
| Camera assignment | A script injected before the page loads lets each instance see only its own camera and the room microphone. |
| Selectors | Meet's buttons are found with patterns from `meet-selectors.json`, which can be edited in the admin portal without an update. |
| Calendar | Calendar REST API with a service account and domain-wide delegation, read-only. |

There are no runtime NuGet dependencies.

## Installation

Download the package from the releases page and install it:

```bash
sudo apt install ./g-room_<version>_amd64.deb
```

Then open `http://<room-pc>:5080/admin/`, sign in as `admin` and follow the setup steps:

1. **Screens:** assign a role to each detected display and pair room tablets with the QR code.
2. **Cameras:** enter address and credentials, then check with "Test image".
3. **Audio:** choose microphone and speakers.
4. **Calendar & accounts:** put the service account key on the room PC as `service-account.json` in the data directory (readable only by the G-Room user). Allow its client ID for the scope `https://www.googleapis.com/auth/calendar.readonly` under domain-wide delegation. Sign in each Meet display once with a room account. Two accounts are recommended, one per Meet display.
5. **Test run:** join a real meeting with all devices.

## Configuration

Room settings are edited in the admin portal and stored in `config.json`. The process itself reads these environment variables, in the package from `/etc/g-room/g-room.env`:

| Variable | Default | Purpose |
|---|---|---|
| `GROOM_ADMIN_PASSWORD` | random, printed in the log at each start | Password of the `admin` user |
| `GROOM_DATA` | `/var/lib/g-room` | Configuration, browser profiles, selectors |
| `GROOM_CONFIG_FILE` | `config.json` in the data directory | Alternative location of the room configuration |
| `GROOM_URLS` | `http://0.0.0.0:5080` | Listen address. `ASPNETCORE_URLS` works too. Must be reachable on 127.0.0.1 for the kiosk browsers. |

The former `MEETROOM_*` names still work.

The "Camera name in Chrome" setting of an IP camera must match the `card_label` of its v4l2loopback device. Defaults are `G-Room Cam 1` and `G-Room Cam 2` on `/dev/video10` and `/dev/video11`.

### Shure Stem and other network microphones

| Connection | Setting | Notes |
|---|---|---|
| USB from the hub to the PC | Local device | Simplest and most reliable |
| Dante with a Dante AVIO USB adapter | Local device | When the PC is not next to the hub |
| Dante in AES67 mode | Network: AES67 / RTP | No extra hardware, but the device must support AES67 and the network needs PTP |

Turn echo cancellation off if all room audio runs through a hub that has its own. Leave it on when you mix several microphones.

## Security

- The admin portal uses basic auth over HTTP. Keep it in a management network or put a TLS reverse proxy in front. The proxy must set `X-Forwarded-For`, because requests from the room PC itself are trusted.
- Room tablets and door signs have individual tokens that can be revoked. Door signs can only read occupancy.
- Meet links are not sent to tablets or door signs. The idle presentation display shows the code of the current meeting unless you turn that off.
- Camera passwords are stored in `config.json` (mode 0600) and are masked in the API and logs.

## Development

You need the .NET 8 SDK. ffmpeg, PipeWire, Chrome and v4l2loopback are only needed for the features that use them; without them the portal still runs and reports what is missing.

```bash
Xvfb :99 -screen 0 5760x1080x24 &          # three virtual 1080p displays side by side
GROOM_DATA=$PWD/data GROOM_ADMIN_PASSWORD=dev dotnet run --project src/GRoom
```

Open `http://localhost:5080/admin/` and set the X display to `:99` under Room type › System.

```bash
dotnet build -warnaserror
dotnet test
```

The web pages in `src/GRoom/wwwroot` are plain HTML, CSS and JavaScript without a build step:

| Page | Purpose |
|---|---|
| `/admin/` | Admin portal |
| `/touch/` | Touch controls |
| `/info/` | Door sign |
| `/idle/?role=participants`, `/idle/?role=presentation` | Idle screens |

## Limitations

- **Meet is controlled through its web interface, which is unofficial.** Google can change it at any time. Usually it is enough to update the selectors in the admin portal.
- G-Room joins as a normal signed-in room account. Check that this fits your organization's policies.
- Not available yet: booking a room from the tablet (calendar access is read-only), PTZ presets, and more than one room per PC.
- G-Room is not affiliated with or endorsed by Google. Google Meet, Google Calendar and Chrome are trademarks of Google LLC.

## License

[AGPL-3.0](LICENSE). The bundled Inter font is licensed under the [SIL Open Font License 1.1](src/GRoom/wwwroot/shared/fonts/LICENSE-Inter.txt).
