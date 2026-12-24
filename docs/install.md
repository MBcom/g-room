# Installing G-Room

G-Room is distributed as a `.deb` package for the room PC. The .NET runtime is included.

| System | amd64 | arm64 |
|---|---|---|
| Debian 12 (bookworm), Debian 13 (trixie) | yes | yes |
| Ubuntu 24.04 LTS | yes | yes |

Use a dedicated machine with a minimal or server installation and no desktop environment. The package adds
machine-wide Chrome policies, and the kiosk session takes over the first console.

## 1. Install the kernel headers

The virtual cameras use the `v4l2loopback` kernel module, which is compiled on your machine and needs the headers
of the running kernel:

```bash
sudo apt update
sudo apt install linux-headers-$(uname -r)
```

To keep the headers in step with kernel updates, also install the matching metapackage: `linux-headers-amd64` or
`linux-headers-arm64` on Debian, `linux-headers-generic` (or `linux-headers-generic-hwe-24.04`) on Ubuntu.

## 2. Install a browser

Google Chrome is not in the Debian or Ubuntu repositories. On amd64, download it from Google. The package also sets
up Google's repository, so Chrome is updated with the system:

```bash
wget https://dl.google.com/linux/direct/google-chrome-stable_current_amd64.deb
sudo apt install ./google-chrome-stable_current_amd64.deb
```

On Debian you can use Chromium instead (`sudo apt install chromium`). If no browser is installed, `apt` picks
Chromium on Debian automatically. On Ubuntu, Chromium is only available as a snap, which G-Room is not tested with.

## 3. Install G-Room

Download the `.deb` for your architecture and `SHA256SUMS` from the
[releases page](https://github.com/MBcom/g-room/releases), then run in the download directory:

```bash
sha256sum --check --ignore-missing SHA256SUMS
sudo apt install ./g-room_*_amd64.deb
```

The controller starts right away and at every boot. The installer:

- creates the system user `g-room` (groups `video`, `audio`, `render`, `input`) with a locked password,
- generates the admin password and shows it once,
- sets up two virtual cameras, `/dev/video10` ("G-Room Cam 1") and `/dev/video11` ("G-Room Cam 2"),
- installs browser policies for Chrome and Chromium.

It does **not** change how the machine boots. That is the next step.

## 4. Turn on the kiosk screens

```bash
sudo g-room-setup-kiosk enable
sudo reboot
```

The user `g-room` is now logged in automatically on the first console (tty1) and the browser windows open on the
monitors. Other consoles (Ctrl+Alt+F2) and SSH keep their normal login. `sudo g-room-setup-kiosk disable` restores
the login prompt, `g-room-setup-kiosk status` shows the current state.

If a display manager such as GDM is installed, turn it off: `sudo systemctl set-default multi-user.target`.

## 5. First run

Open `http://<host>:5080/admin/` from another computer. The user is `admin`. The password is stored in
`/etc/g-room/g-room.env`:

```bash
sudo grep GROOM_ADMIN_PASSWORD /etc/g-room/g-room.env
```

Then set up monitors, cameras, audio, the Google accounts and the calendar in the portal.

> **Security:** the portal uses HTTP with basic authentication. Allow port 5080 only from a management network, or
> put a reverse proxy with TLS in front of it. The password also appears in `/var/log/apt/term.log`, which only
> administrators can read. Change it if that matters to you.

## Configuration files

| Path | Purpose |
|---|---|
| `/etc/g-room/g-room.env` | Admin password, data directory, listen address |
| `/etc/g-room/xinitrc` | Kiosk session; pin the monitor order here with `xrandr` |
| `/etc/modprobe.d/g-room.conf` | Number and names of the virtual cameras |
| `/etc/opt/chrome/policies/managed/g-room.json` | Chrome policies |
| `/etc/chromium/policies/managed/g-room.json` | Chromium policies |
| `/var/lib/g-room/` | Settings from the portal, camera credentials, browser profiles |

After editing `g-room.env`, restart the controller:

```bash
sudo systemctl --user -M g-room@ restart g-room
```

## Upgrade

Download the new `.deb` and install it the same way:

```bash
sudo apt install ./g-room_*_amd64.deb
```

Settings, password and the kiosk login are kept. If you edited one of the configuration files above and the new
version changes it too, `apt` asks which one to keep. The controller restarts during the upgrade, which ends a
running meeting.

## Uninstall

```bash
sudo apt remove g-room   # keeps settings and data
sudo apt purge g-room    # also deletes /etc/g-room, /var/lib/g-room and the user g-room
```

Purging deletes the browser profiles with the Google sign-ins and the calendar service account key. Both commands
turn the kiosk login off. After reinstalling, run `g-room-setup-kiosk enable` again.

## Troubleshooting

**Check the service and its log.** G-Room runs as a systemd *user* service of `g-room`:

```bash
sudo systemctl --user -M g-room@ status g-room
sudo journalctl _SYSTEMD_USER_UNIT=g-room.service -f
```

**Cameras are missing or `/dev/video10` does not exist.** Run `dkms status` and `sudo modprobe v4l2loopback`.

- *Module not found:* install the headers for the running kernel (step 1), then run `sudo dkms autoinstall`.
- *Build fails on Ubuntu with a newer HWE kernel:* the `v4l2loopback-dkms` package may be too old for it. Check
  `/var/lib/dkms/v4l2loopback/*/build/make.log` and use the standard 24.04 kernel (`linux-generic`).
- *"Key was rejected by service":* Secure Boot is on. Enrol the DKMS key with
  `sudo mokutil --import /var/lib/dkms/mok.pub` (Ubuntu: `/var/lib/shim-signed/mok/MOK.der`), reboot and confirm, or
  turn Secure Boot off.
- *Devices have other numbers or names:* the module was loaded with other options. Reboot.

**The portal shows "Waiting for X display".** There is no X server yet, so no browser is started. Turn on the kiosk
screens (step 4) and reboot. The browsers start as soon as the display is there. If the kiosk session is running,
compare the X display in the portal with the one in use.

**The screens stay black or show a login prompt.** Check `g-room-setup-kiosk status`. The X server log is
`/var/lib/g-room/.local/share/xorg/Xorg.0.log` or `/var/log/Xorg.0.log`.

**Windows open on the wrong monitor.** Uncomment and adapt the `xrandr` line in `/etc/g-room/xinitrc`, then reboot.

**No browser window opens.** Check that `google-chrome` or `chromium` is installed and look for errors in the log.
After repeated crashes the pause before the next start grows up to five minutes. The portal shows the exit code and the
pause under *Status & logs*; the "Screens" button there restarts the browsers at once.

**Audio shows "waiting" or "warning".** The text says what is missing. While PipeWire is still starting, G-Room keeps
trying by itself. After connecting a microphone or speakers, use the "Audio" button under *Status & logs*.

**The admin password is lost.** Set a new one in `/etc/g-room/g-room.env` and restart the controller.

**Port 5080 is taken.** Change `ASPNETCORE_URLS` in `/etc/g-room/g-room.env`, then restart the controller. The
browser policy that allows sound without a click names port 5080 and has to be changed as well.

## Building the package

With the .NET 8 SDK on Debian or Ubuntu:

```bash
packaging/debian/build.sh                             # dist/g-room_0.0.0~git…_amd64.deb
VERSION=1.2.3 ARCH=arm64 packaging/debian/build.sh    # cross-build
```
