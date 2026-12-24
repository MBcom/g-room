# Configuration

Everything about the room is set in the admin portal at `http://<room-pc>:5080/admin/`. Sign in as `admin` with the password from the installation.

**Save** stores your changes. **Apply and restart** stores them and restarts audio, cameras and browsers. It ends a running meeting. Names in the portal can differ slightly between versions.

## Room

| Setting | Meaning |
|---|---|
| Room name | Shown on the displays, the panel and the door sign |
| X display | The X server with the monitors, normally `:0`. If there is none, G-Room tries the `DISPLAY` of the kiosk session and otherwise waits |
| Chrome path | For example `/usr/bin/google-chrome` or `/usr/bin/chromium` |
| Meet language | Language Meet is loaded in, `de` or `en`. The [selectors](meet-selectors.md) must match it. |
| Layouts | Meet layout for each display. Tiled for participants and Spotlight for the presentation are the defaults. |
| Start possible from | How many minutes before the booking the Start button appears (10) |
| Leave after the end | Minutes after the end of the booking until the room leaves (10, 0 turns it off) |
| Wait for admission | How long the room waits to be let in, in seconds (300) |

## Screens and monitors

1. Choose **Adopt monitors from xrandr**. G-Room fills in position and size from left to right.
2. Give each screen its role:

| Role | Shows |
|---|---|
| Participants | Meet with the people. Normally the only window with microphone and sound |
| Presentation | A second Meet window for shared content |
| Touch controls | The calendar and the meeting controls |
| Info | The door sign |

3. For the Meet roles, choose the camera and set microphone and sound. **Only one window may have microphone and sound.** Otherwise you get echo.
4. Give every screen a different CDP port. The defaults start at 9301.

If monitors swap places after a reboot, pin the order with `xrandr` in `/etc/g-room/xinitrc`:

```bash
xrandr --output HDMI-1 --mode 1920x1080 --pos 0x0 \
       --output HDMI-2 --mode 1920x1080 --pos 1920x0 \
       --output DP-1   --mode 1920x1080 --pos 3840x0
```

## Cameras

Enter the address, port, user and password, and the RTSP path. Then choose **Test snapshot**. It fetches one image straight from the camera, so you see at once whether the details are right.

The URL template can contain `{user}`, `{pass}`, `{ip}` and `{port}`:

```text
rtsp://{user}:{pass}@{ip}:{port}/stream1
```

Common paths, to be checked against the manual of your model:

| Make | Path |
|---|---|
| Axis | `/axis-media/media.amp` |
| Hikvision | `/Streaming/Channels/101` |
| Lumens | `/stream1` |
| Panasonic | `/MediaInput/h264` |
| PTZOptics | `/1` |

Each camera needs its own virtual device. The device label has to match the name of that device exactly, because Chrome selects the camera by this name:

| Device | Label |
|---|---|
| `/dev/video10` | `G-Room Cam 1` |
| `/dev/video11` | `G-Room Cam 2` |

These two are created by the package. For more, extend `/etc/modprobe.d/g-room.conf` and reboot. TCP is the right transport for most networks.

## Audio

First choose the **speaker output**. If you leave it on the system default, PipeWire decides. Then add one input for each microphone. All inputs are mixed into one room microphone.

**Echo cancellation** uses WebRTC in PipeWire. Leave it on when microphones and speakers are separate devices. Turn it off when all room sound goes through a device that does it itself.

### USB microphone or speakerphone

Add an input of type **Local device** and select the source. If it is missing from the list, check on the room PC whether Linux sees it: `arecord -l` lists the capture devices when `alsa-utils` is installed.

### Shure Stem over USB

1. Connect the Stem Hub to the room PC by USB.
2. Add a **Local device** input and select the Stem Hub.
3. Select the Stem Hub as speaker output as well, if the room speakers are connected to it.
4. Turn echo cancellation off. If you mix in another microphone, leave it on.

### Shure Stem over Dante

1. Connect the Dante port of the hub to the audio network, and a Dante AVIO USB adapter to the room PC.
2. In Dante Controller, route the hub's channel to the adapter.
3. Add a **Local device** input and select the AVIO adapter.

### Shure Stem over AES67

This receives the audio directly from the network. The device must support AES67, and PTP has to run in the network.

1. In Dante Controller, enable AES67 mode and create a multicast flow.
2. Add an input of type **Network: AES67 / RTP**.
3. Copy the values of the flow:

| Setting | Default |
|---|---|
| Multicast group | `239.69.0.1` |
| Port | `5004` |
| Payload type | `97` |
| Encoding | `L24` |
| Sample rate | `48000` |
| Channels | `1` |

If no sound arrives, check IGMP snooping on the switches and whether the firewall on the room PC allows the port.

## Google accounts

Each Meet window has its own browser profile and needs a signed-in Google account. You do this once, on the display itself:

1. Connect a keyboard to the room PC.
2. Under **Screens**, choose **Open Google login** for the Participants display. Its window reopens without kiosk mode at the Google sign-in page.
3. Sign in with the room account.
4. Choose **Back to kiosk**.
5. Repeat this for the Presentation display with the second account.

**Use two accounts if you can.** With one account, the second window can only join if Meet offers to join from another device as well. G-Room never chooses the option that moves the call, because that would remove the first window from the meeting.

Protect these accounts: anyone with access to the room PC can use the signed-in profiles. Give them no more rights than they need.

## Calendar

G-Room reads bookings with a Google Cloud service account and domain-wide delegation. The only permission it needs is read-only access to calendars.

1. In Google Cloud, create a project, enable the **Google Calendar API** and create a **service account**. Create a JSON key for it. Some organizations block key creation by policy.
2. Copy the key to the room PC and install it with tight permissions, then delete the copy:

```bash
sudo install -o g-room -g g-room -m 600 key.json /var/lib/g-room/service-account.json
rm key.json
```

3. In the Google Admin console, open **Security › Access and data control › API controls › Domain-wide delegation**. Add the client ID of the service account with exactly this scope:

```text
https://www.googleapis.com/auth/calendar.readonly
```

4. In the G-Room admin portal under **Calendar**, enter:

| Setting | Value |
|---|---|
| Calendar ID | The ID of the room resource, ending in `@resource.calendar.google.com` |
| Impersonated user | An account that may read this calendar, for example the room account |
| Service account JSON | `/var/lib/g-room/service-account.json` |

5. Enable the calendar and choose **Test connection**. It shows the number of bookings today.

> **Know what this grants:** domain-wide delegation lets the key read the calendars of every user in the domain, not only the room. Keep the key on the room PC only, and revoke it if the PC is lost.

Bookings are cached for a minute, so a new one can take a moment to appear.

## Tablets and door signs

Under **Tablets and door sign**, add a device and choose its type:

- **Room tablet** can start and end meetings and mute the microphone.
- **Door sign** can only read the booking status.

The portal shows an address with a secret token. Open it in the kiosk browser of the device. The token is all that is needed to use the panel, so treat the address like a password. Removing the device in the portal blocks it at once.

For the door sign you can also choose whether titles and organizers are shown and how many days ahead (5). Private bookings never show details.

## Test meeting

Under **Status**, enter a Meet code or link and choose **Join**. The page shows the state of the room, the cameras and the browsers. If joining fails, look at **Logs** and at [Meet selectors](meet-selectors.md).
