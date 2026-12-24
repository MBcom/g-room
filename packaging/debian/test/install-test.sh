#!/bin/bash
# Installs, runs, upgrades, removes and purges the package. Destroys G-Room data on this machine!
# Meant for throw-away containers and CI runners:
#
#   docker run --rm -v "$PWD:/src:ro" debian:bookworm \
#     /src/packaging/debian/test/install-test.sh /src/dist/g-room_*_amd64.deb
#
# With systemd running, the user service and the kiosk login are tested as well.
# Without it (plain container) the controller is started directly.
set -euo pipefail

DEB="$(readlink -f "${1:?usage: install-test.sh <deb>}")"
[[ $EUID -eq 0 && ${CI:-} ]] || { echo "Refusing to run: needs root and CI=1" >&2; exit 1; }
export DEBIAN_FRONTEND=noninteractive
ENV_FILE=/etc/g-room/g-room.env
WORK="$(mktemp -d)"
chmod 755 "$WORK"
SYSTEMD=; [[ ! -d /run/systemd/system ]] || SYSTEMD=1

step() { printf '\n==> %s\n' "$*"; }
fail() { echo "FAIL: $*" >&2; exit 1; }
check() { # check <description> <command...>
  local what="$1"; shift
  "$@" >/dev/null 2>&1 || fail "$what"
  echo "ok: $what"
}
refute() { local what="$1"; shift; ! "$@" >/dev/null 2>&1 || fail "$what"; echo "ok: $what"; }
is() { [[ $2 == "$3" ]] || fail "$1: expected '$3', got '$2'"; echo "ok: $1"; }
status() { curl -s -o /dev/null -w '%{http_code}' --max-time 5 "$@" || true; }
password() { sed -n 's/^GROOM_ADMIN_PASSWORD=//p' "$ENV_FILE"; }
user_systemctl() {
  runuser -u g-room -- env XDG_RUNTIME_DIR="/run/user/$(id -u g-room)" systemctl --user "$@"
}
diagnose() {
  local rc=$?
  ((rc == 0)) || {
    echo "--- diagnostics"
    tail -40 "$WORK/app.log" 2>/dev/null || true
    [[ -z $SYSTEMD ]] || journalctl --no-pager -n 60 _SYSTEMD_USER_UNIT=g-room.service || true
  }
  rm -rf "${WORK:?}"
}
trap diagnose EXIT

# wait_status <description> <regex>: the state of the room, readable without login on the room PC itself
wait_status() {
  local body=
  for _ in $(seq 60); do
    body="$(curl -s --max-time 5 http://127.0.0.1:5080/api/status || true)"
    if grep -qE "$2" <<<"$body"; then echo "ok: $1"; return; fi
    sleep 0.5
  done
  fail "$1: $body"
}

check_portal() {
  local code=
  for _ in $(seq 60); do
    code="$(status http://127.0.0.1:5080/admin/)"
    [[ $code != 000 ]] && break
    sleep 0.5
  done
  is "admin portal asks for a login" "$code" 401
  is "generated password is accepted" "$(status -u "admin:$(password)" http://127.0.0.1:5080/admin/)" 200
  is "default password is rejected" "$(status -u admin:change-me http://127.0.0.1:5080/admin/)" 401
  is "touch page is served" "$(status http://127.0.0.1:5080/touch/)" 200
}

step "Prepare"
apt-get update -qq
case "$(. /etc/os-release && echo "$ID")" in
  debian) headers="linux-headers-$(dpkg --print-architecture)" ;;
  *) headers=linux-headers-generic ;;
esac
# On a booted system the running kernel's headers count, in a container any will do.
[[ -z $SYSTEMD ]] || headers="linux-headers-$(uname -r)"
apt-get install -y -qq --no-install-recommends curl "$headers" >"$WORK/apt.log" 2>&1 ||
  { tail -30 "$WORK/apt.log"; fail "prerequisites"; }

if [[ $SYSTEMD ]]; then
  # GitHub runners point the XDG directories of all users to their own, which breaks PipeWire for others.
  sed -i '/^XDG_/d' /etc/environment
fi
if [[ $SYSTEMD && $headers == *-azure ]]; then
  # CI runners ship a reduced kernel without the video core module.
  apt-get install -y -qq "linux-modules-extra-$(uname -r)" >/dev/null 2>&1 || true
fi

step "Install"
apt-get install -y --no-install-recommends "$DEB" >"$WORK/apt.log" 2>&1 ||
  { tail -60 "$WORK/apt.log"; cat /var/lib/dkms/v4l2loopback/*/build/make.log 2>/dev/null | tail -40; fail "apt install"; }
grep '^g-room:' "$WORK/apt.log" || true
grep -A8 "G-Room admin portal" "$WORK/apt.log" | sed 's/\(Password: *\).*/\1(hidden)/'
is "package state" "$(dpkg-query -W -f '${Status}' g-room)" "install ok installed"
is "password printed on install" "$(tr -d '\r' <"$WORK/apt.log" | sed -n 's/^  Password: *//p')" "$(password)"
[[ $(password | wc -c) -gt 24 ]] || fail "password too short"
is "env file mode" "$(stat -c '%a %U:%G' $ENV_FILE)" "600 g-room:g-room"
is "data dir mode" "$(stat -c '%a %U:%G' /var/lib/g-room)" "700 g-room:g-room"
for g in video audio render input; do
  getent group "$g" >/dev/null || continue
  check "user in group $g" grep -qw "$g" <(id -nG g-room)
done
check "linger enabled" test -e /var/lib/systemd/linger/g-room
refute "kiosk login is off by default" g-room-setup-kiosk status
check "module options parsed" grep -q 'card_label="G-Room Cam 1,G-Room Cam 2"' <(modprobe --showconfig)
if command -v dkms >/dev/null; then
  dkms status
  check "v4l2loopback built by DKMS" grep -q '^v4l2loopback.*installed' <(dkms status)
else
  # Some Ubuntu kernels bring the module along and satisfy the dependency themselves.
  check "v4l2loopback provided by the kernel" modinfo v4l2loopback
fi
refute "wrapper refuses to run without password" env -u GROOM_ADMIN_PASSWORD g-room
if missing="$(find /usr/lib/g-room -name '*.so' -exec ldd {} + | grep 'not found')"; then fail "missing libraries: $missing"; fi
check "systemd unit is valid" env XDG_RUNTIME_DIR="$WORK" systemd-analyze --user verify /usr/lib/systemd/user/g-room.service

step "Run"
if [[ $SYSTEMD ]]; then
  check "user service active" user_systemctl is-active g-room.service
  check "PipeWire answers for the kiosk user" runuser -u g-room -- \
    env XDG_RUNTIME_DIR="/run/user/$(id -u g-room)" pactl info
  modprobe v4l2loopback || fail "modprobe v4l2loopback"
  check "virtual camera 1" test -e /dev/video10
  check "virtual camera 2" test -e /dev/video11
  is "camera 1 label" "$(cat /sys/class/video4linux/video10/name)" "G-Room Cam 1"
  is "camera 2 label" "$(cat /sys/class/video4linux/video11/name)" "G-Room Cam 2"
else
  set -a; . "$ENV_FILE"; set +a
  setsid runuser -u g-room -- g-room >"$WORK/app.log" 2>&1 &
  app=$!
fi
check_portal
# There is no X server yet, so no browser may be started (each start would be a crash).
wait_status "browsers wait for the X display" '"state":"waiting-for-display","pid":null,"restarts":0'
if [[ $SYSTEMD ]]; then
  wait_status "audio chain is up" '"audio":"(ok|warning) \([^"]*echo cancellation (on|off)[^"]*"'
  is "virtual microphone is the default" "$(runuser -u g-room -- \
    env XDG_RUNTIME_DIR="/run/user/$(id -u g-room)" pactl get-default-source)" groom_mic
else
  wait_status "audio waits for PipeWire" '"audio":"waiting for the sound server'
fi
[[ $SYSTEMD ]] || { kill -- "-$app" 2>/dev/null || pkill -u g-room; wait "$app" || true; }

step "Kiosk login"
g-room-setup-kiosk enable
g-room-setup-kiosk enable >/dev/null
is "kiosk status" "$(g-room-setup-kiosk status)" enabled
is "profile written once" "$(grep -c 'exec startx' /var/lib/g-room/.bash_profile)" 1
check "profile syntax" bash -n /var/lib/g-room/.bash_profile
if [[ $SYSTEMD ]]; then
  check "getty override active" grep -q 'autologin g-room' <(systemctl cat getty@tty1.service)
fi

step "Upgrade"
old_password="$(password)"
echo "# local change" >> /etc/g-room/xinitrc
dpkg-deb -R "$DEB" "$WORK/next"
sed -i 's/^Version: .*/&+upgrade1/' "$WORK/next/DEBIAN/control"
dpkg-deb -Zgzip -z1 -b "$WORK/next" "$WORK/next.deb" >/dev/null
apt-get install -y "$WORK/next.deb" >"$WORK/apt.log" 2>&1 || { tail -40 "$WORK/apt.log"; fail "upgrade"; }
check "new version installed" grep -q 'upgrade1' <(dpkg-query -W -f '${Version}' g-room)
is "password kept" "$(password)" "$old_password"
refute "password not printed again" grep -q "$old_password" "$WORK/apt.log"
check "local xinitrc change kept" grep -q "local change" /etc/g-room/xinitrc
is "kiosk login kept" "$(g-room-setup-kiosk status)" enabled
[[ -z $SYSTEMD ]] || check_portal

step "Remove"
apt-get remove -y g-room >"$WORK/apt.log" 2>&1 || { tail -40 "$WORK/apt.log"; fail "remove"; }
check "password file kept" test -e $ENV_FILE
check "data kept" test -d /var/lib/g-room
refute "tty1 login restored" test -e /etc/systemd/system/getty@tty1.service.d/g-room-autologin.conf
refute "linger disabled" test -e /var/lib/systemd/linger/g-room
is "service stopped" "$(status http://127.0.0.1:5080/admin/)" 000

step "Purge"
apt-get purge -y g-room >"$WORK/apt.log" 2>&1 || { tail -40 "$WORK/apt.log"; fail "purge"; }
for path in /etc/g-room /var/lib/g-room /usr/lib/g-room /etc/modprobe.d/g-room.conf \
  /etc/opt/chrome/policies/managed/g-room.json; do
  refute "$path removed" test -e "$path"
done
if getent passwd g-room; then
  grep -a userdel "$WORK/apt.log" || true
  ps -u g-room -o pid,ppid,lstart,cgroup,args || true
  fail "user removed"
fi
echo "ok: user removed"

printf '\nAll checks passed.\n'
