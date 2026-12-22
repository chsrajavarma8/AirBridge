# AirBridge 1.1 – Security Report

**Date:** 22 December 2026 (first edition 21 December 2026) · **Scope:** the computer apps (Windows app; desktop app for macOS/Linux, which also runs in a terminal), their local server, and the phone web app.

This report describes the security design, what was tested, the **actual results**, and the known limitations. Every result listed as passed was actually run, on the date given in its section. Anything that was not run says so.

---

## 1. Threat model

| Who | What they can do | Goal |
| --- | --- | --- |
| Someone else on the same Wi-Fi (passive) | Watch all traffic | Read files, names, codes |
| Someone else on the same Wi-Fi (active) | Intercept, change, replay or inject traffic; pretend to be the computer or the phone | Steal or plant files, take over a pairing |
| A web page open in the phone's or computer's browser | Send requests to the local server | Cross-site requests, DNS rebinding |
| A malicious phone that once paired | Send crafted requests | Write outside the download folder, crash the app, exhaust resources |
| Another user account on the same computer | Read files in other profiles | Steal paired-device secrets or settings |
| Someone on the internet | Reach the computer through the router | Any access |

Out of scope: a compromised phone or computer (malware already running as the user), and physical access to an unlocked device.

## 2. Design

### 2.1 Pairing (no passwords to type, protected against interception)

1. The phone creates a fresh X25519 key pair and sends its public key.
2. The computer replies with its own fresh public key **and a commitment** (SHA-256 hash) to a random 32-byte nonce, before it has seen the phone's nonce.
3. The phone sends its random nonce; the computer then reveals its own.
4. Both sides compute the X25519 shared secret and derive a **6-digit code** = HMAC-SHA256(shared, both public keys, both nonces), reduced to 6 digits.
5. The user compares the two codes and confirms on both screens.

An attacker in the middle would have two different shared secrets, so the codes would differ. Because the computer commits to its nonce first, an attacker cannot try many keys to find matching codes: the chance of a match is 1 in 1,000,000 per attempt. Codes expire after **2 minutes**, at most **4 requests** can wait at once, **5 wrong code attempts** close a request, and the pairing endpoints are rate-limited (6 requests and 12 confirmations per minute per address).

The result of pairing is a 256-bit **device credential** derived with HKDF-SHA256 from the shared secret and the whole exchange. It is never sent over the network.

### 2.2 Connections

Every time the phone connects, both sides make **new ephemeral X25519 keys** and authenticate them with the device credential (HMAC-SHA256 over the exchange; the computer proves knowledge of the credential too). HKDF-SHA256 then derives three keys: a request-signing key, a phone→computer key and a computer→phone key. Old traffic stays safe even if the credential later leaks (forward secrecy).

- Each request carries a session id, a single-use 128-bit nonce and an HMAC-SHA256 signature over the method, path, nonce and body hash. Replayed or altered requests are refused.
- Sessions are bound to the phone's IP address, expire after inactivity (default 30 minutes), and the pairing must be renewed after a set number of days (default 30).
- Optionally, every connection must be approved on the computer.

### 2.3 Encryption of content

- Encryption is **on by default**. The computer can require it (default) so that phones cannot turn it off; turning it off needs a clear warning (and the PIN, if set).
- Request and response bodies, and every live-update message, are sealed with **ChaCha20-Poly1305** (IETF, 96-bit random nonces) with associated data binding them to the session, the request nonce and the direction. Live-update messages also carry a strictly increasing counter.
- **Files and file names** are encrypted end to end in **1 MiB chunks**. A per-file key is derived with HKDF from the direction key, a random 32-byte salt and the transfer id. Each chunk's nonce is its index; the associated data contains the transfer id, the chunk index, the total number of chunks and a **final-chunk flag**. Reordered, dropped, duplicated, truncated or modified chunks fail authentication.
- After decryption, every file is checked against the **SHA-256** hash declared by the sender. If anything fails, the partial file is deleted and nothing is kept.
- Keys exist only in memory and are wiped when a session ends.
- The phone uses audited, dependency-free libraries (`@noble/curves`, `@noble/ciphers`, `@noble/hashes`) because Safari does not offer its built-in crypto API on plain-HTTP pages. Randomness comes from `crypto.getRandomValues`, which is available there. The computer uses .NET and BouncyCastle. No cryptographic primitive was written by hand.
- Both implementations are checked against the **same fixed test vectors** (key exchange, code, credential, session keys, signature, chunk ciphertext), proving they agree byte for byte.

### 2.4 The local server

- Listens **only** on private addresses (10/8, 172.16/12, 192.168/16, link-local IPv6 and loopback) and refuses requests from any other source address. No UPnP, no port forwarding, no relay.
- Host-header and Origin checks (against DNS rebinding and cross-site requests); `Sec-Fetch-Site: cross-site` is refused.
- Strict response headers: Content-Security-Policy (`default-src 'self'`, `object-src 'none'`, `frame-ancestors 'none'`), X-Frame-Options DENY, X-Content-Type-Options nosniff, Referrer-Policy no-referrer, Cross-Origin-Opener/Resource-Policy same-origin, Permissions-Policy denying camera, microphone, location and more.
- Global rate limit (1,200 requests/minute per address) plus tighter limits on pairing, connection opening and download links.
- JSON bodies are limited to 256 KiB; uploads may not exceed the size the sender announced.
- **File names:** path separators removed, characters Windows forbids replaced (including `:`, which blocks alternate data streams), reserved device names (CON, NUL, COM1…) prefixed, invisible text-direction characters removed (so `invoice‮txt.exe` cannot pose as a text file), and the length limited. Every final path is checked to be inside the download folder. Files are saved only there.
- Received files get the Windows **Mark of the Web**, so Windows SmartScreen and Office treat them as downloaded from the internet. AirBridge never opens a received file itself (it only shows it in its folder), and programs, scripts, shortcuts and disk images are flagged with a warning to open them only if you trust the sender.
- Error messages never reveal paths on the computer.

### 2.5 Data on the computer

- Settings, paired devices and the optional HTTPS certificate are encrypted at rest: **DPAPI** (current Windows user) on Windows; on macOS/Linux AES-256-GCM with a random key in a file readable only by the user (mode 0600).
- The optional app **PIN** is stored as a PBKDF2-SHA256 hash (210,000 iterations, random salt). After 5 wrong attempts it locks with exponential back-off (30 s, 60 s, 120 s…). The PIN protects Settings, device management and turning encryption off.
- **Logs** are local, rotated daily, kept 7 days, at most 10 MB per file, and can be deleted from Settings. A scrubber removes full paths, the account name and one-time download links before anything is written. File contents, keys, tokens and PINs are never logged. There is no telemetry.

### 2.6 Firewall

- **Windows:** the installer (all-users install) and the in-app button create one inbound rule for the AirBridge program only, **Private profile only**, remote addresses **LocalSubnet** only. Never Public. Re-creating removes the old rule first (no duplicates), and the uninstaller removes it. The app warns when the current network is marked Public and explains how to change it.
- **macOS / Ubuntu:** AirBridge never runs `sudo` or changes the firewall. It detects an active ufw and shows the exact commands (with a Copy button in the window; printed in the terminal version) to allow, and later remove, only your local subnet and port. On macOS it shows the `socketfilterfw` commands for the app bundle, and the app asks for Local Network access with a plain explanation.
- **Received files are marked as downloaded:** Mark of the Web on Windows, the quarantine attribute on macOS, so the system checks programs and scripts before they first open.
- The app also warns when a VPN adapter is active, and reports when the computer cannot reach its own address.

### 2.7 Panic button

**Stop Sharing** (in the main window and the tray menu, no PIN needed) stops the server, ends every session, wipes session keys and cancels all transfers at once.

---

## 3. Test results (run 21 and 22 December 2026)

| Suite | What it covers | Result |
| --- | --- | --- |
| Server and security tests (xUnit, `dotnet test --project AirBridge.Tests`) | Pairing (correct code, man-in-the-middle, reveal-once, lockout after 5 wrong codes, expiry, rate limit, disabled pairing, low-order keys); connection handshake; signatures and replay; IP binding; encrypted bodies and tampering; idle and trust expiry; confirm-every-connection; Forget device wipes keys; Stop Sharing; Origin/Host/cross-site blocking; oversize bodies; security headers; path traversal, reserved names, alternate data streams; encrypted upload/download with **tampered, reordered, truncated, wrong-key and wrong-length chunks**; SHA-256 mismatch deletes the partial file; resume; Mark of the Web; encrypted WebSocket and forged messages; PIN hashing and lockout; data protection; log scrubbing; cross-implementation crypto vectors; the macOS quarantine mark | **105 / 105 passed** (22 Dec; on Windows. CI now also runs the suite on Ubuntu and macOS) |
| Fuzz tests (part of the above, fixed seed) | 20,000 random file names (never escape the folder, no unsafe characters); 3,000 mutated ciphertexts (never decrypt, never throw); 260 garbage API requests (never a server error) | **passed** — they found 3 real issues, all fixed: a name beginning with `..` was wrongly refused, truncation could leave a trailing dot, invisible direction characters were kept |
| Phone crypto tests (Vitest, `npm test`) | Same vectors as the computer; tamper, reorder, truncate, wrong key; chunk counting; low-order keys; man-in-the-middle code mismatch | **6 / 6 passed** |
| Phone type check (`tsc`) | Whole phone app | **passed** |
| Windows end-to-end acceptance (real app + WebKit iPhone emulation, `AirBridge.Tests/e2e/acceptance.mjs`) | Launch, QR code, pairing with matching codes and confirmation on both sides, encrypted transfers both ways with SHA-256 check, Quick Save, 64 MB transfers, refusing to turn encryption off without the warning, settings encrypted at rest, PIN (correct and wrong), themes, languages, legal pages, startup entry (no duplicates), tray behaviour, clean exit | **20 / 20 automated checks passed**, 1 manual (tray menu, which UI Automation cannot reach) |
| Terminal app end-to-end (`AirBridge.Tests/e2e/host-smoke.mjs`, run on Windows) | Start, LAN address, pairing with matching codes, encrypted transfers both ways with SHA-256, settings and device list encrypted at rest, Stop Sharing, Forget all | **8 / 8 passed** |
| macOS/Linux desktop app end-to-end (`AirBridge.Tests/e2e/gui-smoke.mjs`, the real window driven through UI Automation, run on Windows, 22 Dec) | Opens and starts sharing on a private address; choosing the folder with the folder picker; pairing with matching codes and confirmation required in the window; encrypted transfers both ways (phone → computer accepted in the window, computer → phone chosen with the file picker) with SHA-256 match; turning encryption off needs the warning; PIN stored only as a hash in encrypted settings; Forget device; Stop Sharing; closing the window quits; device list encrypted at rest | **11 / 11 passed** (two runs). Testing found and fixed 2 bugs: closing the window hung, and switches had no names for screen readers |
| Windows installer on a real PC (22 Dec) | 1.1.0 (per-user): upgrade over a running older version (closes it cleanly, keeps settings), Installed apps shows the version and publisher, Start menu shortcut, app starts; silent uninstall removes program files, shortcut, Installed apps and startup entries and keeps settings; reinstall leaves one entry. **1.1.1 (all users, with administrator approval):** removes the earlier per-user copy and keeps settings, installs to Program Files with exactly one Installed apps entry, replaces all old "AirBridge" firewall rules with one rule (Private profile, LocalSubnet, AirBridge only), app starts and serves | **passed** after fixing 1 bug: Setup refused to continue while AirBridge was running instead of closing it. Not tested: uninstalling the all-users install |
| .NET security analyzers (all security rules, as errors) | Server, macOS/Linux app, terminal app, tests, Windows app | **0 findings** |
| `dotnet list package --vulnerable --include-transitive` | All NuGet packages | **0 vulnerable** |
| `npm audit` | Phone app (incl. development tools) | **0 vulnerabilities** (the test runner was upgraded from Vitest 3 to 5 to fix 3 advisories in development-only packages) |
| Secret scan of every committed file (pattern scan: private keys, cloud/API tokens, passwords, certificate files) | Repository | **0 findings** |
| CodeQL (C#, JavaScript/TypeScript, security-extended) on GitHub | Repository | **C#: 0 alerts. JavaScript: 1 medium alert** (`js/missing-origin-check` in the phone's file-hashing worker). It is a dedicated worker, which only its own page can message, so it was not exploitable; an origin check and message validation were added anyway. |
| gitleaks secret scan on GitHub (full history) | Repository | **Passed** after allow-listing the two cryptography test-vector files (their values come from fixed dummy inputs and are not secrets); the first run flagged exactly those two lines |
| GitHub CI on Windows, Ubuntu and macOS | Tests, Windows app build, vulnerability scans; on Ubuntu and macOS: the test suite, the terminal build, and the desktop app opening its window (Ubuntu under a virtual display) and in terminal mode, each checked live | **Passed** (a test that was timing-sensitive on the slower CI machine was fixed first) |

## 4. OWASP ASVS 4.0 checklist (relevant parts)

| Area | Requirement (summary) | Status |
| --- | --- | --- |
| V2 Authentication | No default or shared secrets; strong credential (256-bit); brute-force protection | ✅ pairing code + lockout + rate limits; credentials never transmitted |
| V2.8 Out-of-band verification | Codes short-lived, single use | ✅ 2 minutes, single use |
| V3 Session management | Random, ≥128-bit session ids; idle timeout; logout invalidates; bound to client | ✅ 128-bit sid, per-request signatures, IP binding, idle expiry, logout/forget wipe keys |
| V4 Access control | Deny by default; checks on every request; no access to other devices' transfers | ✅ tested (other device gets 404) |
| V5 Validation | Input validation, size limits, safe file names, path traversal | ✅ tested and fuzzed |
| V6 Cryptography | Approved algorithms; authenticated encryption; unique nonces; CSPRNG; no custom primitives | ✅ X25519, HKDF-SHA256, HMAC-SHA256, ChaCha20-Poly1305, SHA-256, PBKDF2 |
| V7 Errors and logging | No sensitive data in logs or errors | ✅ scrubber + tests |
| V8 Data protection | Sensitive data encrypted at rest; no caching of sensitive responses | ✅ DPAPI/AES-GCM; `Cache-Control: no-store` on API |
| V9 Communications | Encrypt all traffic | ⚠️ content is end-to-end encrypted; the phone page itself is served over plain HTTP unless HTTPS is turned on (see limitations) |
| V12 Files | Size limits, no execution, stored outside web root, safe names | ✅ plus Mark of the Web and a warning on programs and scripts |
| V13 API | Anti-CSRF (custom signed headers), Origin checks, content types | ✅ |
| V14 Configuration | Security headers, dependency scanning, no secrets in repository | ✅ |

## 5. Known limitations (honest list)

1. **The phone page is delivered over plain HTTP by default.** File contents and names are encrypted end to end, but the page's code itself arrives unencrypted. An *active* attacker on the same Wi-Fi could, in principle, replace that code before it reaches the phone and thereby defeat the protection. Defences: use AirBridge on trusted, password-protected Wi-Fi; or turn on **HTTPS** in Settings and check the certificate fingerprint shown on the computer when Safari asks. A self-signed certificate cannot be trusted automatically by Safari; this is a limitation of local-network web apps.
2. **Large encrypted downloads to the phone:** encrypted files are decrypted inside the phone's browser, which must hold the whole file in memory. Above the in-page limit (default 512 MB, configurable), the computer refuses to send a file encrypted and explains why. Sending large files from the phone to the computer has no such limit.
3. **Not tested on a real iPhone or a real Mac.** The phone side was tested in WebKit (Safari's engine) emulating an iPhone 15. The macOS/Linux app and the terminal version were tested end to end on Windows; on Ubuntu and macOS the GitHub CI checks that they open and serve the phone page, but pairing and transfers were not run there.
4. **No independent audit.** The design uses only standard primitives and libraries, but has not been reviewed by an external security firm.
5. **Unsigned builds** trigger Windows SmartScreen and macOS Gatekeeper warnings unless a code-signing certificate is configured. Always compare downloads with `checksums.txt`.
6. **VPN and client-isolation detection** are best-effort hints (by adapter name and a self-reachability check), not guarantees.
7. A paired phone that is lost or stolen keeps its credential until you **Forget** it on the computer or the pairing expires (default 30 days).

## 6. Reporting

See [SECURITY.md](SECURITY.md).
