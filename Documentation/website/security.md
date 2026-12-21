# Security, in simple words

## Your files never leave your network

AirBridge sends files directly between your devices over your own Wi-Fi. There is no server in the middle, no cloud storage and no account. Nobody — including the developer — can see your files.

## Everything is locked with encryption

Think of every file as being put in a locked box before it leaves your device. Only your other device has the key. AirBridge does this for file contents, file names and all messages between the devices, so other people on the same Wi-Fi only see scrambled data.

New keys are made **every time** your phone connects, so even if someone recorded today's traffic, it would not help them tomorrow.

## The 6-digit code protects your pairing

When you pair, both screens show a 6-digit code made from the secret keys. If someone tried to sit in the middle and pretend to be your computer or your phone, the two codes would be different. That is why you should always **compare the codes** before confirming.

## Damaged or changed files are thrown away

Files travel in pieces, and every piece is sealed. If a piece is changed, removed or put in the wrong order, AirBridge notices. At the end, the whole file is checked against its fingerprint. Anything that does not match is deleted — you never get a corrupted or altered file.

## Only your devices, only your network

- AirBridge accepts connections only from your local network, never from the internet.
- Only paired phones can send or receive, and you can forget a phone at any time.
- You can require approval for every connection, and require pairing again after a number of days.
- **Stop Sharing** ends everything at once.

## Your computer stays tidy and private

- Settings and the list of paired phones are stored **encrypted** on your computer.
- An optional **PIN** protects settings and security choices.
- AirBridge keeps short local logs to help with problems, but never the contents of your files, passwords or keys — and it sends nothing anywhere.

## Things to keep in mind

- Use AirBridge on Wi-Fi you trust, with a password.
- Keep encryption **on**. AirBridge warns you clearly before you can turn it off.
- Only open received programs if you trust the sender.

More detail: [SECURITY_REPORT.md](https://github.com/chsrajavarma8/AirBridge/blob/main/SECURITY_REPORT.md).
