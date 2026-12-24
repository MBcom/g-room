#!/usr/bin/env bash
# MeetRoom – Installation auf Ubuntu Server 24.04 (Raum-PC mit 3 Monitoren).
# Aufruf aus dem Repo-Root:  sudo ./deploy/setup.sh
set -euo pipefail

APP_DIR=/opt/meetroom
DATA_DIR=/var/lib/meetroom
KIOSK_USER=meetroom
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(dirname "$HERE")"

[[ $EUID -eq 0 ]] || { echo "Bitte mit sudo ausführen"; exit 1; }

echo "==> Pakete"
apt-get update
DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
  dotnet-sdk-8.0 aspnetcore-runtime-8.0 \
  ffmpeg v4l2loopback-dkms v4l-utils linux-headers-$(uname -r) \
  pipewire pipewire-pulse wireplumber pulseaudio-utils libspa-0.2-modules \
  xserver-xorg xinit openbox x11-xserver-utils unclutter-xfixes \
  fonts-inter fonts-noto-color-emoji curl ca-certificates

if ! command -v google-chrome >/dev/null; then
  echo "==> Google Chrome"
  curl -fsSL -o /tmp/chrome.deb https://dl.google.com/linux/direct/google-chrome-stable_current_amd64.deb
  apt-get install -y /tmp/chrome.deb
fi

echo "==> Kiosk-User"
id "$KIOSK_USER" &>/dev/null || useradd -m -s /bin/bash -G video,audio,render "$KIOSK_USER"
UID_K=$(id -u "$KIOSK_USER")
mkdir -p "$DATA_DIR" && chown -R "$KIOSK_USER:$KIOSK_USER" "$DATA_DIR" && chmod 700 "$DATA_DIR"

echo "==> v4l2loopback (2 virtuelle Kameras)"
install -m 644 "$HERE/v4l2loopback.conf" /etc/modprobe.d/meetroom-v4l2loopback.conf
echo v4l2loopback > /etc/modules-load.d/meetroom.conf
modprobe -r v4l2loopback 2>/dev/null || true
modprobe v4l2loopback

echo "==> Chrome-Policies"
install -d /etc/opt/chrome/policies/managed
install -m 644 "$HERE/chrome-policy.json" /etc/opt/chrome/policies/managed/meetroom.json

echo "==> App bauen"
dotnet publish "$ROOT/MeetRoom.csproj" -c Release -o "$APP_DIR"
chown -R root:root "$APP_DIR"

echo "==> Autologin + X-Session"
install -d /etc/systemd/system/getty@tty1.service.d
cat > /etc/systemd/system/getty@tty1.service.d/autologin.conf <<EOF
[Service]
ExecStart=
ExecStart=-/sbin/agetty --autologin $KIOSK_USER --noclear %I \$TERM
EOF
install -o "$KIOSK_USER" -m 755 "$HERE/xinitrc" /home/$KIOSK_USER/.xinitrc
grep -q startx /home/$KIOSK_USER/.bash_profile 2>/dev/null || \
  echo '[[ -z $DISPLAY && $(tty) == /dev/tty1 ]] && exec startx -- -nocursor' >> /home/$KIOSK_USER/.bash_profile
chown "$KIOSK_USER:$KIOSK_USER" /home/$KIOSK_USER/.bash_profile

echo "==> systemd-User-Service"
install -d -o "$KIOSK_USER" /home/$KIOSK_USER/.config/systemd/user
install -o "$KIOSK_USER" -m 644 "$HERE/meetroom.service" /home/$KIOSK_USER/.config/systemd/user/meetroom.service
if [[ ! -f /home/$KIOSK_USER/.config/meetroom.env ]]; then
  PW=$(head -c 18 /dev/urandom | base64 | tr -d '/+=')
  printf 'MEETROOM_ADMIN_PASSWORD=%s\nMEETROOM_DATA=%s\n' "$PW" "$DATA_DIR" > /home/$KIOSK_USER/.config/meetroom.env
  chown "$KIOSK_USER:$KIOSK_USER" /home/$KIOSK_USER/.config/meetroom.env && chmod 600 /home/$KIOSK_USER/.config/meetroom.env
  echo "    Admin-Passwort: $PW   (in /home/$KIOSK_USER/.config/meetroom.env)"
fi
loginctl enable-linger "$KIOSK_USER"
sudo -u "$KIOSK_USER" XDG_RUNTIME_DIR=/run/user/$UID_K systemctl --user daemon-reload || true
sudo -u "$KIOSK_USER" XDG_RUNTIME_DIR=/run/user/$UID_K systemctl --user enable meetroom || true

echo "==> Firewall-Hinweis: Admin-Portal läuft auf Port 5080 (Basic Auth). Nur aus dem Management-Netz freigeben."
echo "Fertig. Neustart: sudo reboot  →  danach http://<raum-pc>:5080/admin/"
