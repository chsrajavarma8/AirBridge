# Download

Get the latest version from the **[Releases page](https://github.com/chsrajavarma8/AirBridge/releases/latest)**.

| Your computer | Download |
| --- | --- |
| Windows 10 (version 2004) or Windows 11, 64-bit | `AirBridge-Setup.exe` (recommended) or the portable `.zip` |
| Mac with Apple silicon (M1 or later), macOS 14+ | `AirBridge-…-osx-arm64.dmg` |
| Mac with Intel processor, macOS 14+ | `AirBridge-…-osx-x64.dmg` |
| Ubuntu 22.04 or later, Debian (64-bit PC) | `airbridge_…_amd64.deb` or `AirBridge-…-linux-x64.tar.gz` |
| Ubuntu/Debian on 64-bit ARM | `airbridge_…_arm64.deb` or `AirBridge-…-linux-arm64.tar.gz` |

## Phone requirements

- iPhone with **Safari** on iOS 15 or later.
- On the **same Wi-Fi** as the computer.

## Check your download

Each release includes `checksums.txt`. To check a file:

- **Windows (PowerShell):** `Get-FileHash .\AirBridge-Setup.exe -Algorithm SHA256`
- **macOS:** `shasum -a 256 AirBridge-*.dmg`
- **Ubuntu:** `sha256sum airbridge_*.deb`

The result must match the line for that file in `checksums.txt`.

## About security warnings

The downloads are not yet signed with a paid code-signing certificate, so:

- **Windows** may show "Windows protected your PC". Click **More info → Run anyway** (after checking the checksum).
- **macOS** may say the app is from an unidentified developer. Right-click (or Control-click) it and choose **Open**.
