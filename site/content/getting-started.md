# Getting started

G-Room is a controller for a Google Meet room. It runs on a Linux PC in the room, shows the meeting on one or two displays, and gives people a touch panel to start it. This page takes you from an empty mini-PC to a first test meeting.

## What you need

- A PC with Debian 12, Debian 13 or Ubuntu 24.04, without a desktop environment. See [Hardware](hardware.md).
- One to three displays, connected to that PC.
- One or two IP cameras with an RTSP stream, and their user name and password.
- A microphone and speakers.
- One Google account per Meet display. Two displays work best with two accounts, for example `room-1@example.com` and `room-1-presentation@example.com`.
- For the calendar: Google Workspace, a room calendar, and someone who can change settings in the Admin console.
- A keyboard, for signing in the accounts once.

## Steps

1. **Install the package.** Follow [Installation](../../docs/install.md). At the end the kiosk windows open on the displays and the admin portal answers at `http://<room-pc>:5080/admin/`.
2. **Assign the screens.** Adopt the detected monitors and give each one a role. See [Screens](configuration.md#screens-and-monitors).
3. **Connect the cameras.** Enter address and credentials, then test the image. See [Cameras](configuration.md#cameras).
4. **Choose the audio devices.** Pick microphones and speakers. See [Audio](configuration.md#audio).
5. **Sign in the Google accounts.** Open login mode for each Meet display. See [Google accounts](configuration.md#google-accounts).
6. **Connect the calendar.** Create a service account and enter the calendar ID. See [Calendar](configuration.md#calendar).
7. **Run a test meeting.** Create a meeting on your laptop, then enter its code under **Status** in the admin portal. Check picture, sound and echo with someone in another place.

You can skip step 6 at first. Without a calendar, meetings are started with a code.

## How the pieces fit

| Piece | What it does |
|---|---|
| Cameras | `ffmpeg` reads each RTSP stream and writes it to a `v4l2loopback` device. Chrome sees a normal webcam. If a camera fails, a placeholder image keeps the device alive until the camera is back. |
| Camera assignment | A small script in each Meet window only lets it see the camera you assigned. |
| Audio | PipeWire mixes all inputs into one room microphone, with optional echo cancellation. |
| Browsers | Up to three Chrome processes, each with its own profile and monitor. They start once the X display is available. A watchdog restarts them if they crash, with growing pauses if it happens repeatedly. |
| Meet control | The controller connects to Chrome over the DevTools protocol (CDP). It handles dialogs, microphone and camera, joining, layout and leaving. |
| Selectors | The button labels it looks for are text patterns you can edit. See [Meet selectors](meet-selectors.md). |
| Calendar | Google Calendar API with read-only access. |
| Supervision | When the host ends the meeting, or the booking plus a grace period is over, the room leaves and the displays return to idle. |

## Before you rely on it

Joining a meeting automates the Meet website. That is not an official interface, and Google can change it. Read [Meet selectors](meet-selectors.md) so you know what to do when that happens, and check that using room accounts this way fits your own agreements and rules.
