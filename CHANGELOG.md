# Changelog

All notable changes to AirBridge are listed here. Versions follow [Semantic Versioning](https://semver.org).

## [1.0.0] – 2026-12-21

First public release.

### Added
- Windows app with QR code pairing, a 6-digit comparison code, and sending and receiving files and folders.
- Phone web app for Safari (iPhone): nothing to install.
- End-to-end encryption, on by default, with clear "Encrypted" indicators; turning it off requires confirmation.
- SHA-256 verification of every file; partial files are deleted if a check fails.
- Device list with first-paired and last-seen dates, Forget device, Disconnect all, re-pairing after a chosen number of days, and an option to confirm every connection.
- App PIN protecting settings, device management and turning encryption off.
- Stop Sharing button that ends every connection and transfer at once.
- Optional HTTPS with a certificate created for this computer, showing its fingerprint.
- Windows Firewall rule limited to private networks and the local subnet; Public network and VPN warnings.
- Terminal app for macOS and Ubuntu (also runs on Windows) with the same security.
- Light, dark and accent themes; English, Telugu and Hindi.
- Installer, portable zip, macOS zip/dmg, Ubuntu .deb and .tar.gz, with SHA-256 checksums.
