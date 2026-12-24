#!/usr/bin/env bash
# Builds g-room_<version>_<arch>.deb from a self-contained .NET publish.
#
#   packaging/debian/build.sh                      # amd64, version derived from git
#   ARCH=arm64 VERSION=1.2.3 packaging/debian/build.sh
#
# Environment:
#   VERSION   Release version with or without leading "v" (default: development version from git)
#   ARCH      amd64 (default) or arm64
#   PROJECT   Project to publish (default: src/GRoom/GRoom.csproj)
#   OUT_DIR   Where the .deb is written (default: dist/)
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
ARCH="${ARCH:-amd64}"
PROJECT="${PROJECT:-src/GRoom/GRoom.csproj}"
OUT_DIR="${OUT_DIR:-$ROOT/dist}"
[[ $PROJECT = /* ]] || PROJECT="$ROOT/$PROJECT"

die() { echo "build.sh: $*" >&2; exit 1; }

case "$ARCH" in
  amd64) RID=linux-x64 ;;
  arm64) RID=linux-arm64 ;;
  *) die "unsupported ARCH '$ARCH' (amd64, arm64)" ;;
esac
[[ -f $PROJECT ]] || die "project $PROJECT not found (set PROJECT=)"

# Timestamps come from the last commit, so the same commit yields the same package.
export SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-$(git -C "$ROOT" log -1 --format=%ct)}"

if [[ -n ${VERSION:-} ]]; then
  SEMVER="${VERSION#v}"
  [[ $SEMVER =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] ||
    die "version '$VERSION' is not MAJOR.MINOR.PATCH[-prerelease]"
  DEB_VERSION="$SEMVER"
  # 1.2.3-rc.1 becomes 1.2.3~rc.1, which dpkg sorts before 1.2.3.
  [[ $SEMVER != *-* ]] || DEB_VERSION="${SEMVER%%-*}~${SEMVER#*-}"
else
  stamp="$(date -u -d "@$SOURCE_DATE_EPOCH" +%Y%m%d%H%M%S)"
  sha="$(git -C "$ROOT" rev-parse --short=7 HEAD)"
  SEMVER="0.0.0-git$stamp.g$sha"
  DEB_VERSION="0.0.0~git$stamp.g$sha"
fi

WORK="$(mktemp -d)"
trap 'rm -rf "${WORK:?}"' EXIT
STAGE="$WORK/stage"
APP="$STAGE/usr/lib/g-room"
DOC="$STAGE/usr/share/doc/g-room"
mkdir -p "$APP" "$DOC" "$STAGE/DEBIAN" "$OUT_DIR"

echo "==> Publishing $(basename "$PROJECT") for $RID ($DEB_VERSION)"
dotnet publish "$PROJECT" -c Release -r "$RID" --self-contained true -o "$APP" \
  -p:Version="$SEMVER" -p:InvariantGlobalization=true -p:ContinuousIntegrationBuild=true \
  -p:DebugType=none -p:DebugSymbols=false -nologo

# The assembly is GRoom; the pre-rename prototype is accepted for test builds.
if [[ ! -f $APP/GRoom ]]; then
  name="$(basename "$PROJECT" .csproj)"
  [[ -f $APP/$name ]] || die "publish output contains no GRoom executable"
  mv "$APP/$name" "$APP/GRoom"
fi
[[ -d $APP/wwwroot && -d $APP/Assets ]] || die "publish output lacks wwwroot or Assets"

# Optional LTTng tracing provider: needs liblttng-ust, which we do not want to depend on.
find "$APP" -name libcoreclrtraceptprovider.so -delete

echo "==> Staging files"
F="$HERE/files"
install -Dm755 "$F/g-room"               "$STAGE/usr/bin/g-room"
install -Dm755 "$F/g-room-setup-kiosk"   "$STAGE/usr/sbin/g-room-setup-kiosk"
install -Dm644 "$F/g-room.service"       "$STAGE/usr/lib/systemd/user/g-room.service"
install -Dm755 "$F/xinitrc"              "$STAGE/etc/g-room/xinitrc"
install -Dm644 "$F/modprobe.conf"        "$STAGE/etc/modprobe.d/g-room.conf"
install -Dm644 "$F/modules-load.conf"    "$STAGE/etc/modules-load.d/g-room.conf"
install -Dm644 "$F/chrome-policy.json"   "$STAGE/etc/opt/chrome/policies/managed/g-room.json"
install -Dm644 "$F/chrome-policy.json"   "$STAGE/etc/chromium/policies/managed/g-room.json"
install -Dm644 "$F/lintian-overrides"    "$STAGE/usr/share/lintian/overrides/g-room"
# Started with every user manager, but ConditionUser= limits it to the g-room user.
mkdir -p "$STAGE/usr/lib/systemd/user/default.target.wants"
ln -s ../g-room.service "$STAGE/usr/lib/systemd/user/default.target.wants/g-room.service"

{
  cat "$F/copyright"
  # AGPL-3 is not in /usr/share/common-licenses, so the full text has to be shipped.
  printf '\nLicense: AGPL-3.0\n'
  sed -e 's/[[:space:]]*$//' -e 's/^$/./' -e 's/^/ /' "$ROOT/LICENSE"
} > "$DOC/copyright"
notices="$(dirname "$(readlink -f "$(command -v dotnet)")")/ThirdPartyNotices.txt"
[[ ! -f $notices ]] || gzip -9nc "$notices" > "$DOC/dotnet-third-party-notices.txt.gz"

gzip -9n > "$DOC/changelog.gz" <<EOF
g-room ($DEB_VERSION) stable; urgency=medium

  * Release notes: https://github.com/MBcom/g-room/releases

 -- G-Room contributors <27956078+MBcom@users.noreply.github.com>  $(LC_ALL=C date -u -R -d "@$SOURCE_DATE_EPOCH")
EOF

# Only the apphost and the crash dump helper are executable.
# (The symbolic mode also clears a setgid bit inherited from the temp directory.)
find "$STAGE" -type d -exec chmod u=rwx,go=rx,a-s {} +
find "$APP" -type f -exec chmod 644 {} +
chmod 755 "$APP/GRoom"
[[ ! -f $APP/createdump ]] || chmod 755 "$APP/createdump"

echo "==> Writing control files"
for s in postinst prerm postrm; do install -m755 "$HERE/maintainer/$s" "$STAGE/DEBIAN/$s"; done
(cd "$STAGE" && find etc -type f -printf '/%p\n' | LC_ALL=C sort) > "$STAGE/DEBIAN/conffiles"
(cd "$STAGE" && find usr -type f -print0 | LC_ALL=C sort -z | xargs -0 md5sum) > "$STAGE/DEBIAN/md5sums"
size="$(du -sk --apparent-size "$STAGE/usr" "$STAGE/etc" | awk '{s+=$1} END {print s}')"
sed -e "s/@VERSION@/$DEB_VERSION/" -e "s/@ARCH@/$ARCH/" -e "s/@SIZE@/$size/" \
  "$HERE/control.in" > "$STAGE/DEBIAN/control"
chmod 644 "$STAGE"/DEBIAN/{control,conffiles,md5sums}
find "$STAGE" -exec touch -h -d "@$SOURCE_DATE_EPOCH" {} +

DEB="$OUT_DIR/g-room_${DEB_VERSION}_${ARCH}.deb"
# xz explicitly: dpkg-deb on Ubuntu would pick zstd.
dpkg-deb --root-owner-group -Zxz --build "$STAGE" "$DEB"
echo "$DEB"
