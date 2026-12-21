# Security Policy

## Supported versions

Only the latest release of AirBridge receives security fixes.

## Reporting a vulnerability

Please **do not open a public issue** for security problems. Instead, use GitHub's private reporting:
**Security → Report a vulnerability** on https://github.com/chsrajavarma8/AirBridge, or email
satyanarayanarajavarma@gmail.com with "AirBridge security" in the subject.

Include what you found, how to reproduce it, and which version and operating system you used.
You will get an acknowledgement within 7 days. Please allow up to 90 days for a fix before
disclosing details publicly.

## How AirBridge protects you (summary)

- Works only on your local network. It listens only on private (LAN) addresses and refuses
  connections from public addresses. There is no cloud, relay, account, UPnP or port forwarding.
- Pairing uses a fresh X25519 key exchange. Both screens show a 6-digit code derived from the
  exchange; if someone in the middle tampered with it, the codes differ. The laptop commits to its
  key before seeing the phone's, so an attacker cannot search for a matching code.
- Every connection derives new keys (forward secrecy). Requests are signed, single-use and bound
  to the device's IP address. Messages and files are encrypted with ChaCha20-Poly1305 in 1 MiB
  chunks; each chunk's position and "last chunk" flag are authenticated, so reordered, truncated
  or modified data is rejected. Every file is checked with SHA-256 before it is kept.
- Settings, paired devices and the optional HTTPS certificate are encrypted on disk (DPAPI on
  Windows; a per-user key file elsewhere). Logs never contain file contents, keys, tokens, PINs or
  full paths, and nothing is sent anywhere.

The full design and test results are in [SECURITY_REPORT.md](SECURITY_REPORT.md).

## Code signing

Release builds are signed only when a certificate is configured in the repository secrets
(`AIRBRIDGE_SIGN_PFX_BASE64`, `AIRBRIDGE_SIGN_PASSWORD`). No certificate is ever committed.
Unsigned builds can trigger Windows SmartScreen ("Windows protected your PC"); verify the
download against `checksums.txt` from the release page, then choose **More info → Run anyway**.
