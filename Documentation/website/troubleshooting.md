# Troubleshooting

## The phone can't open the address

**Different networks.** The phone and the computer must be on the **same Wi-Fi**. A phone on mobile data, or on a "Guest" network while the computer is on the main one, cannot reach the computer. Turn off mobile data for a moment and check the Wi-Fi name on both.

**Client isolation.** Many guest, hotel, café, school and office networks stop devices from talking to each other ("AP isolation" or "client isolation"). AirBridge cannot work there. Use your home Wi-Fi, or turn on the **phone's Personal Hotspot** and connect the computer to it.

**Firewall.** The computer's firewall may block incoming connections. See the [firewall guide](firewall.md). On Windows, the app's **Allow through firewall** button does this in one step.

**Public network (Windows).** If Windows treats the network as **Public**, incoming connections are blocked. AirBridge shows a warning. Change it to **Private** (Settings → Network & internet → Wi-Fi → your network) — only for networks you trust.

**VPN.** VPN apps on the computer or the phone can send traffic elsewhere or block the local network. AirBridge warns when it sees a VPN on the computer. Pause the VPN, or enable "allow local network access" in its settings.

**Wrong address.** If the computer has several network connections, the QR code may show the wrong one. On Windows, choose the network in **Settings → Network**. The terminal version lists other addresses under the main one.

**Port in use.** If another program uses AirBridge's port, the Windows app picks the next free port automatically and updates the QR code. On macOS and Ubuntu, AirBridge also moves to the next free port; you can set a fixed port in **Settings → Network → Port**.

## The address changed

If the router gives the computer a new address, AirBridge notices and shows a new QR code. Scan it again; the phone stays paired. If you turned on **Only from the paired address**, a phone whose own address changed must pair again (or turn that option off).

## "Can't verify the certificate" (HTTPS)

With HTTPS turned on, Safari warns because the certificate was made by your own computer, not by a public authority. On the computer, open **Settings → Security → HTTPS** and note the **fingerprint**. In Safari, tap **Show Details**, check that the certificate's SHA-256 fingerprint matches, then **visit this website**. If the fingerprints differ, don't continue.

## Pairing says the code is wrong or expired

Codes last **2 minutes**. After 5 wrong attempts the request is closed. Start pairing again on the phone. If the codes on the two screens **don't match**, cancel — something on the network may be interfering.

## A transfer failed with "integrity"

A piece of the file was damaged or changed on the way, so AirBridge discarded it. Try again; if it keeps happening, the Wi-Fi may be unreliable or something on the network is altering traffic.

## A large file won't send to the phone encrypted

Encrypted files are unlocked inside Safari, which must hold the whole file in memory. Above the in-page limit (512 MB by default; **Settings → Files**), AirBridge refuses to send a file encrypted and tells you why. Send it from the phone to the computer instead, split it, or — on a network you fully trust — turn encryption off for that transfer.

## The phone says it was signed out

The pairing expired, the device was forgotten on the computer, or Safari's website data was cleared. Pair again.

## Where are the logs?

Windows: `%LOCALAPPDATA%\AirBridge\logs` (Settings → About → Logs). macOS: `~/Library/Application Support/AirBridge/logs`. Ubuntu: `~/.config/airbridge/logs`. Logs never contain file contents, keys or PINs.
