#!/usr/bin/env bash
# Builds AirBridge for macOS and Linux: the desktop window app, which also runs in a terminal
# with --terminal (used automatically when there is no graphical session, such as over SSH).
#
#   packaging/package-unix.sh <rid> [output-dir]
#
#   rid: osx-arm64 | osx-x64 | linux-x64 | linux-arm64
#
# Produces in output-dir (default artifacts/release):
#   macOS:  AirBridge-<ver>-<rid>.zip (AirBridge.app) and, when run on macOS, AirBridge-<ver>-<rid>.dmg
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
pub="$stage/publish"
dotnet publish "$root/AirBridge.Gui/AirBridge.Gui.csproj" -c Release -r "$rid" --self-contained true \
  -p:PublishSingleFile=false -p:DebugType=none -o "$pub" -v minimal
for f in AirBridge wwwroot/index.html Legal/privacy.md; do
  [ -e "$pub/$f" ] || { echo "publish output is missing $f" >&2; exit 1; }
done
icon="$root/AirBridge.Mobile/public/icon-512.png"

case "$rid" in
  osx-*)
    bundle="$stage/dist/AirBridge.app"
    mkdir -p "$bundle/Contents/MacOS" "$bundle/Contents/Resources"
    cp -a "$pub/." "$bundle/Contents/MacOS/"
    cp "$root/LICENSE" "$bundle/Contents/Resources/LICENSE.txt"
    icon_key=""
    if command -v iconutil >/dev/null 2>&1 && command -v sips >/dev/null 2>&1; then
      set_dir="$stage/AirBridge.iconset"; mkdir -p "$set_dir"
      for n in 16 32 128 256; do
        sips -z $n $n "$icon" --out "$set_dir/icon_${n}x${n}.png" >/dev/null
        sips -z $((n*2)) $((n*2)) "$icon" --out "$set_dir/icon_${n}x${n}@2x.png" >/dev/null
      done
      cp "$icon" "$set_dir/icon_512x512.png"
      iconutil -c icns "$set_dir" -o "$bundle/Contents/Resources/AirBridge.icns"
      icon_key="<key>CFBundleIconFile</key><string>AirBridge</string>"
    fi
    cat > "$bundle/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>AirBridge</string>
  <key>CFBundleDisplayName</key><string>AirBridge</string>
  <key>CFBundleIdentifier</key><string>site.rajavarma.airbridge</string>
  <key>CFBundleExecutable</key><string>AirBridge</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSHumanReadableCopyright</key><string>Copyright © 2026 Chekuri Satyanarayana Raja Varma</string>
  <key>NSLocalNetworkUsageDescription</key><string>AirBridge shares files with your phone over your Wi-Fi. It needs local network access so your phone can connect.</string>
  $icon_key
</dict>
</plist>
PLIST
    # Ad-hoc signature (no Apple Developer ID): lets the bundle run on Apple silicon.
    # macOS still shows an "unidentified developer" warning the first time.
    if command -v codesign >/dev/null 2>&1; then codesign --force --deep --sign - "$bundle"; fi
    cat > "$stage/dist/README.txt" <<TXT
AirBridge $version – secure file sharing with your phone over your own Wi-Fi.

Drag AirBridge.app to Applications and open it. The first time, macOS may say it can't
check the developer: right-click AirBridge.app, choose Open, then Open again.
When macOS asks to allow incoming connections or local network access, choose Allow.

Terminal version (same features): /Applications/AirBridge.app/Contents/MacOS/AirBridge --terminal

https://github.com/chsrajavarma8/AirBridge
TXT
    (cd "$stage/dist" && zip -qry "$out/AirBridge-$version-$rid.zip" AirBridge.app README.txt)
    if command -v hdiutil >/dev/null 2>&1; then
      ln -s /Applications "$stage/dist/Applications"
      hdiutil create -volname "AirBridge $version" -srcfolder "$stage/dist" -ov -format UDZO "$out/AirBridge-$version-$rid.dmg" >/dev/null
    fi
    ;;
  linux-*)
    app="$stage/AirBridge"
    cp -a "$pub" "$app"
    cp "$root/LICENSE" "$app/LICENSE.txt"
    cp "$icon" "$app/airbridge.png"
    printf '#!/bin/sh\nexec "$(dirname "$(readlink -f "$0")")/AirBridge" --terminal "$@"\n' > "$app/airbridge-terminal"
    chmod 0755 "$app/airbridge-terminal" "$app/AirBridge"
    cat > "$app/README.txt" <<TXT
AirBridge $version – secure file sharing with your phone over your own Wi-Fi.

Start the app:            ./AirBridge
Terminal version:         ./airbridge-terminal   (type 'help' once it runs)

Open the address it shows in Safari on your iPhone (or scan the QR code), compare the
6-digit code on both screens and confirm. If the ufw firewall is on, the app shows the
exact command to allow your Wi-Fi; it never runs sudo for you.

https://github.com/chsrajavarma8/AirBridge
TXT
    tar -C "$stage" -czf "$out/AirBridge-$version-$rid.tar.gz" AirBridge
    if command -v dpkg-deb >/dev/null 2>&1; then
      arch=$([ "$rid" = linux-arm64 ] && echo arm64 || echo amd64)
      deb="$stage/deb"
      mkdir -p "$deb/DEBIAN" "$deb/opt/airbridge" "$deb/usr/bin" "$deb/usr/share/doc/airbridge" \
        "$deb/usr/share/applications" "$deb/usr/share/icons/hicolor/512x512/apps"
      cp -a "$pub/." "$deb/opt/airbridge/"
      chmod 0755 "$deb/opt/airbridge/AirBridge"
      printf '#!/bin/sh\nexec /opt/airbridge/AirBridge "$@"\n' > "$deb/usr/bin/airbridge-app"
      printf '#!/bin/sh\nexec /opt/airbridge/AirBridge --terminal "$@"\n' > "$deb/usr/bin/airbridge"
      chmod 0755 "$deb/usr/bin/airbridge" "$deb/usr/bin/airbridge-app"
      cp "$icon" "$deb/usr/share/icons/hicolor/512x512/apps/airbridge.png"
      cat > "$deb/usr/share/applications/airbridge.desktop" <<DESK
[Desktop Entry]
Type=Application
Name=AirBridge
Comment=Share files with your phone over your own Wi-Fi
Exec=/opt/airbridge/AirBridge
Icon=airbridge
Terminal=false
Categories=Network;FileTransfer;
DESK
      cp "$root/LICENSE" "$deb/usr/share/doc/airbridge/copyright"
      size=$(du -sk "$deb/opt" | cut -f1)
      cat > "$deb/DEBIAN/control" <<CTL
Package: airbridge
Version: $version
Section: net
Priority: optional
Architecture: $arch
Installed-Size: $size
Depends: libc6, libicu74 | libicu72 | libicu70 | libicu-dev, libssl3 | libssl1.1, zlib1g, libx11-6, libice6, libsm6, libfontconfig1
Maintainer: Chekuri Satyanarayana Raja Varma <satyanarayanarajavarma@gmail.com>
Homepage: https://github.com/chsrajavarma8/AirBridge
Description: Secure file sharing with your phone over local Wi-Fi
 AirBridge shares files between this computer and a phone on the same Wi-Fi,
 end-to-end encrypted, with no cloud and no account. Open AirBridge from the
 applications menu, or run 'airbridge' in a terminal.
CTL
      # It never changes the firewall itself; this only reminds the user.
      cat > "$deb/DEBIAN/postinst" <<'POST'
#!/bin/sh
set -e
if command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q "Status: active"; then
  echo "AirBridge: ufw is active. Open AirBridge: it shows the command that allows your Wi-Fi."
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
