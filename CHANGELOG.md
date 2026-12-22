# Changelog

All notable changes to AirBridge are listed here. Versions follow [Semantic Versioning](https://semver.org).

## [1.1.1] – 2026-12-22

### Changed
- Windows: Setup always installs AirBridge for all users (in Program Files). It asks for administrator permission once, and always adds the firewall rule that allows AirBridge only on private networks and only from your local network. The "install for me only" choice is gone.
- An earlier "for me only" copy is removed automatically during Setup, so only one AirBridge remains. Your settings and paired devices are kept.

### Removed
- The "Check for updates" button in Settings › About. New versions are on the GitHub Releases page.
- The support email can no longer be edited: Send feedback, Report a bug and Suggest a feature always open a new email to satyanarayanarajavarma@gmail.com. The macOS and Ubuntu app has the same three buttons.

## [1.1.0] – 2026-12-22

### Added
- Desktop app for macOS and Ubuntu, with a window like the Windows app: QR code, pairing codes to confirm, accepting files, sending files and folders (picker or drag and drop), paired devices, security settings, optional PIN, Stop Sharing, and the legal pages. It can still run in a terminal with `--terminal`, and does so automatically when there is no graphical session (for example over SSH).
- macOS: AirBridge.app bundle (in the .dmg and .zip) that asks for local network access with a clear explanation.
- Ubuntu: the .deb adds AirBridge to the applications menu; `airbridge` still starts the terminal version.
- On macOS, files you receive get the system's "downloaded" quarantine mark, so macOS checks apps and scripts before they first open (Windows already marks received files the same way).
- End-to-end test of the macOS/Ubuntu app window, and CI checks that it opens and starts sharing on Ubuntu and macOS.
- Real screenshots in the README.

### Fixed
- Closing the macOS/Ubuntu app window now always stops sharing and quits.
- Switches in the macOS/Ubuntu app have names for screen readers.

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
