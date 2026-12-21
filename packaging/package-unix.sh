#!/usr/bin/env bash
# Builds the AirBridge terminal app for macOS and Linux.
#
#   packaging/package-unix.sh <rid> [output-dir]
#
#   rid: osx-arm64 | osx-x64 | linux-x64 | linux-arm64
#
# Produces in output-dir (default artifacts/release):
#   macOS:  AirBridge-<ver>-<rid>.zip  and, when run on macOS, AirBridge-<ver>-<rid>.dmg
#   Linux:  AirBridge-<ver>-<rid>.tar.gz  and, when dpkg-deb is available, airbridge_<ver>_<arch>.deb
#
# Requires the .NET 10 SDK and Node.js 20+ (to build the phone web app once).
set -euo pipefail
rid="${1:?usage: package-unix.sh <rid> [output-dir]}"
root="$(cd "$(dirname "$0")/.." && pwd)"
out="${2:-$root/artifacts/release}"
mkdir -p "$out"
out="$(cd "$out" && pwd)"   # absolute: the zip step runs from another directory
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$root/Directory.Build.props" | head -1)"

if [ ! -f "$root/AirBridge.Mobile/dist/index.html" ]; then
  (cd "$root/AirBridge.Mobile" && npm ci --no-audit --no-fund && npm run build)
fi

stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
app="$stage/AirBridge"
dotnet publish "$root/AirBridge.Host/AirBridge.Host.csproj" -c Release -r "$rid" --self-contained true \
  -p:PublishSingleFile=false -p:DebugType=none -o "$app" -v minimal
for f in airbridge wwwroot/index.html Legal/privacy.md; do
  [ -e "$app/$f" ] || { echo "publish output is missing $f" >&2; exit 1; }
done
cp "$root/LICENSE" "$app/LICENSE.txt"
cat > "$app/README.txt" <<TXT
AirBridge $version – secure file sharing with your phone over your own Wi-Fi.

Start it from a terminal:
  ./airbridge            (type 'help' once it runs)

Open the address it prints in Safari on your iPhone (or scan the QR code), compare the
6-digit code on both screens and type 'confirm 1'. Type 'firewall' for firewall steps.

https://github.com/chsrajavarma8/AirBridge
TXT

case "$rid" in
  osx-*)
    (cd "$stage" && zip -qry "$out/AirBridge-$version-$rid.zip" AirBridge)
    if command -v hdiutil >/dev/null 2>&1; then
      hdiutil create -volname "AirBridge $version" -srcfolder "$stage" -ov -format UDZO "$out/AirBridge-$version-$rid.dmg" >/dev/null
    fi
    ;;
  linux-*)
    tar -C "$stage" -czf "$out/AirBridge-$version-$rid.tar.gz" AirBridge
    if command -v dpkg-deb >/dev/null 2>&1; then
      arch=$([ "$rid" = linux-arm64 ] && echo arm64 || echo amd64)
      deb="$stage/deb"
      mkdir -p "$deb/DEBIAN" "$deb/opt/airbridge" "$deb/usr/bin" "$deb/usr/share/doc/airbridge"
      cp -a "$app/." "$deb/opt/airbridge/"
      ln -s /opt/airbridge/airbridge "$deb/usr/bin/airbridge"
      cp "$root/LICENSE" "$deb/usr/share/doc/airbridge/copyright"
      size=$(du -sk "$deb/opt" | cut -f1)
      cat > "$deb/DEBIAN/control" <<CTL
Package: airbridge
Version: $version
Section: net
Priority: optional
Architecture: $arch
Installed-Size: $size
Depends: libc6, libicu74 | libicu72 | libicu70 | libicu-dev, libssl3 | libssl1.1, zlib1g
Maintainer: Chekuri Satyanarayana Raja Varma <satyanarayanarajavarma@gmail.com>
Homepage: https://github.com/chsrajavarma8/AirBridge
Description: Secure file sharing with your phone over local Wi-Fi
 AirBridge shares files between this computer and a phone on the same Wi-Fi,
 end-to-end encrypted, with no cloud and no account. Run 'airbridge' in a terminal.
CTL
      # It never changes the firewall itself; this only reminds the user.
      cat > "$deb/DEBIAN/postinst" <<'POST'
#!/bin/sh
set -e
if command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q "Status: active"; then
  echo "AirBridge: ufw is active. Run 'airbridge' and type 'firewall' for the command that allows your Wi-Fi."
fi
exit 0
POST
      chmod 0755 "$deb/DEBIAN/postinst"
      dpkg-deb --root-owner-group --build "$deb" "$out/airbridge_${version}_${arch}.deb" >/dev/null
    fi
    ;;
  *) echo "unknown rid $rid" >&2; exit 2 ;;
esac
ls -la "$out"
