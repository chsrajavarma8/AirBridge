# AirBridge

**Secure file sharing between your computer and your phone over your own Wi-Fi.**
No cloud, no account, no cables, and nothing to install on the phone.

[![CI](https://github.com/chsrajavarma8/AirBridge/actions/workflows/ci.yml/badge.svg)](https://github.com/chsrajavarma8/AirBridge/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

**[⬇ Download the latest release](https://github.com/chsrajavarma8/AirBridge/releases/latest)** · [All releases](https://github.com/chsrajavarma8/AirBridge/releases)

Developed by **Chekuri Satyanarayana Raja Varma**.

---

## What it is

AirBridge runs on your computer and shows a QR code. Scan it with your iPhone, check that both screens show the same 6-digit code, and you can send photos, videos and documents in both directions over your local Wi-Fi. Files go straight from one device to the other; they never touch the internet.

## Features

- **Works in the phone's browser.** Scan the QR code with the Camera; Safari opens AirBridge. Nothing to install.
- **End-to-end encrypted by default.** File contents and names are encrypted between the two devices; a lock and "Encrypted" are shown on both. Turning encryption off requires a clear warning.
- **Safe pairing.** A fresh key exchange and a 6-digit code to compare on both screens stops anyone in between. Codes expire after 2 minutes; wrong guesses lock pairing.
- **Exact copies.** Files are never compressed, resized or converted. Every file is checked with SHA-256; a damaged file is thrown away, never kept.
- **Big files.** Files are streamed in chunks, so even very large videos transfer without filling memory, and interrupted uploads resume.
- **Your rules.** Ask before saving or Quick Save, a folder per sender, never overwrite silently, confirm every connection, re-pair after a set number of days.
- **Device list.** See when each phone first paired and was last seen; forget one device or disconnect all.
- **App PIN** for settings, device management and turning encryption off.
- **Stop Sharing** button that ends every connection and transfer at once.
- **Local only.** Accepts connections only from your local network; a Windows firewall rule limited to private networks and your subnet. Warnings for Public networks and VPNs.
- **Private.** No account, no tracking, no analytics, nothing sent to the developer.
- **Light and dark themes**, accent colours; English, Telugu and Hindi.
- **Windows app**, and a **desktop app for macOS and Ubuntu** with the same security (it also runs in a terminal, for servers or SSH).

## Screenshots

| Windows app | Pairing on the iPhone |
| --- | --- |
| ![Windows app showing the QR code](docs/screenshots/windows-home.png) | ![iPhone showing the 6-digit pairing code](docs/screenshots/iphone-pair.png) |
| **Same code on the computer** | **Paired and encrypted** |
| ![Windows app showing the same pairing code](docs/screenshots/windows-pair.png) | ![iPhone ready to send, with the Encrypted indicator](docs/screenshots/iphone-send.png) |
| **Settings › Security** | **macOS and Ubuntu app** |
| ![Windows security settings](docs/screenshots/windows-security.png) | ![The macOS and Ubuntu app window](docs/screenshots/desktop-app-connect.png) |

## Download

From the **[latest release](https://github.com/chsrajavarma8/AirBridge/releases/latest)**:

| System | File |
| --- | --- |
| Windows 10 (2004) / 11, 64-bit | `AirBridge-Setup.exe` (installer) or `AirBridge-<version>-win-x64-portable.zip` |
| macOS 14+ (Apple silicon) | `AirBridge-<version>-osx-arm64.dmg` or `.zip` |
| macOS 14+ (Intel) | `AirBridge-<version>-osx-x64.dmg` or `.zip` |
| Ubuntu 22.04+ / Debian (x64, ARM64) | `airbridge_<version>_amd64.deb` / `_arm64.deb`, or `AirBridge-<version>-linux-x64.tar.gz` |

Check your download against **`checksums.txt`** (SHA-256) on the release page.

On Windows, Setup installs AirBridge for all users and asks for administrator permission once. That lets it add a firewall rule allowing AirBridge only on private networks and from your local network.

The builds are not code-signed yet. On Windows, SmartScreen may say "Windows protected your PC": choose **More info → Run anyway** after checking the checksum. On macOS, drag **AirBridge.app** to Applications, then right-click it and choose **Open** the first time.

## How to use

1. Start AirBridge on your computer: from the Start menu (Windows), Applications (macOS) or the app menu (Ubuntu). For a terminal-only version, run `airbridge` (Ubuntu) or `/Applications/AirBridge.app/Contents/MacOS/AirBridge --terminal` (macOS).
2. Make sure your phone is on the **same Wi-Fi**. Scan the QR code, or type the address shown into Safari.
3. Tap **Pair with laptop**. Check that **both screens show the same 6-digit code**, then confirm on both. (Terminal version: type `confirm 1`.)
4. Send files from either side. On the phone, tap **Accept**, then **Save** to keep a file.

### If the phone can't connect

- Both devices must be on the **same network**. Guest, hotel and office Wi-Fi often isolate devices from each other — use your home Wi-Fi or the phone's hotspot.
- **Windows:** if the network is marked **Public**, set it to **Private** (Settings → Network & internet → Wi-Fi → your network), or use **Allow through firewall** in AirBridge.
- **Ubuntu (ufw):** `sudo ufw allow from 192.168.1.0/24 to any port 8765 proto tcp` (use your own subnet and port; the app prints the exact command). Remove it later with `sudo ufw delete allow from 192.168.1.0/24 to any port 8765 proto tcp`.
- **macOS:** allow incoming connections when asked. Check with `/usr/libexec/ApplicationFirewall/socketfilterfw --getglobalstate`.
- Pause **VPN** apps on both devices.

Full guides, firewall commands and an FAQ are in the [Project Guide](Documentation/AirBridge-Project-Guide.pdf) and [Documentation/website](Documentation/website).

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and [Node.js 20 or newer](https://nodejs.org).

### Windows (PowerShell)

```powershell
git clone https://github.com/chsrajavarma8/AirBridge.git
cd AirBridge
cd AirBridge.Mobile; npm ci; npm run build; cd ..          # phone web app
dotnet test --project AirBridge.Tests                     # tests
dotnet run --project AirBridge.Desktop -p:Platform=x64    # run the Windows app
# Installer, portable zip and checksums → Installer\Output
powershell -ExecutionPolicy Bypass -File Installer\build-installer.ps1
```

### macOS (Terminal)

```bash
git clone https://github.com/chsrajavarma8/AirBridge.git
cd AirBridge
(cd AirBridge.Mobile && npm ci && npm run build)          # phone web app
dotnet run --project AirBridge.Gui                        # run the app (add -- --terminal for the terminal version)
packaging/package-unix.sh osx-arm64                       # or osx-x64 → artifacts/release (.zip, .dmg)
```

### Ubuntu

```bash
# Install the .NET 10 SDK (https://learn.microsoft.com/dotnet/core/install/linux-ubuntu) and Node.js 20+ first
git clone https://github.com/chsrajavarma8/AirBridge.git
cd AirBridge
(cd AirBridge.Mobile && npm ci && npm run build)          # phone web app
dotnet run --project AirBridge.Gui                        # run the app (add -- --terminal for the terminal version)
packaging/package-unix.sh linux-x64                       # → artifacts/release (.tar.gz, .deb)
```

### Tests

```bash
dotnet test --project AirBridge.Tests                     # server, security, encryption, fuzz tests
cd AirBridge.Mobile && npm test                           # phone crypto tests
```

End-to-end tests (Windows; they drive the real app and an emulated iPhone): see `AirBridge.Tests/e2e`.

## Project layout

| Folder | Contents |
| --- | --- |
| `AirBridge.Server` | The local server, pairing, encryption and transfers (shared by all apps) |
| `AirBridge.Desktop` | Windows app |
| `AirBridge.Gui` | Desktop app for macOS and Linux (also runs on Windows, and in a terminal with `--terminal`) |
| `AirBridge.Host` | Terminal-only build of the same app |
| `AirBridge.Mobile` | Phone web app |
| `AirBridge.Tests` | Automated tests |
| `Installer`, `packaging` | Windows installer and macOS/Linux packages |
| `Documentation` | Legal pages, project guide and website text |

## Security and privacy

- How AirBridge protects you, test results and known limitations: [SECURITY_REPORT.md](SECURITY_REPORT.md)
- Report a vulnerability privately: [SECURITY.md](SECURITY.md)
- [Privacy Policy](Documentation/Legal/privacy.md) · [Terms of Use](Documentation/Legal/terms.md) · [Cookie Policy](Documentation/Legal/cookies.md)

## Contributing

Issues and pull requests are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md) and the [Code of Conduct](CODE_OF_CONDUCT.md).

## License

[MIT](LICENSE) © 2026 Chekuri Satyanarayana Raja Varma

## Developer

AirBridge is developed by **Chekuri Satyanarayana Raja Varma** — [rajavarma.site](https://rajavarma.site) · satyanarayanarajavarma@gmail.com
