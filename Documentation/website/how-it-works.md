# How it works

## The idea

Your computer and your phone are usually on the same Wi-Fi. AirBridge lets them talk to each other **directly** over that network, without sending anything to the internet.

When AirBridge runs, your computer offers a small private page on your local network. Your phone opens that page in Safari by scanning a QR code. From then on, files travel straight between the two devices.

## Step by step

1. **Start.** AirBridge shows a QR code containing your computer's local address (for example `http://192.168.1.5:8765`).
2. **Connect.** Scan the code with the iPhone Camera and open the link, or type the address into Safari.
3. **Pair.** Tap *Pair with laptop*. Both devices create secret keys and agree on a shared secret. From that secret, each screen shows a **6-digit code**.
4. **Compare and confirm.** If the codes match, confirm on both devices. If they don't, cancel — something is interfering.
5. **Send.** Choose files on either device. The other device accepts them (or Quick Save saves them automatically).
6. **Verify.** Each file is checked on arrival. Only a perfect copy is kept.

## Next time

Your phone remembers the pairing, so next time it simply reconnects — with brand-new encryption keys for every connection. After the period you choose (30 days by default), you pair again.

## What you need

- Both devices on the **same Wi-Fi** (internet access is not needed).
- A network that allows devices to see each other. Some guest, hotel and office networks block this.
