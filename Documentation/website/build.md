# Build from source

AirBridge is open source. You need the .NET 10 SDK (https://dotnet.microsoft.com/download), Node.js 20 or newer (https://nodejs.org) and Git.

## Windows (PowerShell)

```powershell
git clone https://github.com/chsrajavarma8/AirBridge.git
cd AirBridge
cd AirBridge.Mobile; npm ci; npm run build; cd ..
dotnet test --project AirBridge.Tests
dotnet run --project AirBridge.Desktop -p:Platform=x64
```

Installer, portable zip and checksums (in `Installer\Output`):

```powershell
powershell -ExecutionPolicy Bypass -File Installer\build-installer.ps1
```

Optional signing: set `AIRBRIDGE_SIGN_PFX` (and `AIRBRIDGE_SIGN_PASSWORD`) or `AIRBRIDGE_SIGN_THUMBPRINT` before running the script. Never commit a certificate.

## macOS

```bash
git clone https://github.com/chsrajavarma8/AirBridge.git
cd AirBridge
(cd AirBridge.Mobile && npm ci && npm run build)
dotnet run --project AirBridge.Host
packaging/package-unix.sh osx-arm64     # or osx-x64; output in artifacts/release
```

## Ubuntu

```bash
git clone https://github.com/chsrajavarma8/AirBridge.git
cd AirBridge
(cd AirBridge.Mobile && npm ci && npm run build)
dotnet run --project AirBridge.Host
packaging/package-unix.sh linux-x64     # or linux-arm64; .tar.gz and .deb in artifacts/release
```

## Tests

```bash
dotnet test --project AirBridge.Tests        # pairing, encryption, security, transfers, fuzzing
cd AirBridge.Mobile && npm test              # phone-side encryption tests
```

## Releases

Pushing a version tag (for example `v1.0.1`) runs the release workflow on GitHub, which builds Windows, macOS and Ubuntu packages, adds `checksums.txt`, and attaches everything to a GitHub Release.
