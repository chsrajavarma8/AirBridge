# Install guides

## Windows

1. Download **AirBridge-Setup.exe** from the [Releases page](https://github.com/chsrajavarma8/AirBridge/releases/latest).
2. Double-click it. If SmartScreen says "Windows protected your PC", click **More info → Run anyway**.

   > _Screenshot placeholder: SmartScreen dialog with "More info" highlighted._

3. Choose **Install for me only** (no administrator rights needed) or **Install for all users**.
4. Pick the options you want:
   - **Create a desktop shortcut**
   - **Start AirBridge when I sign in to Windows**
   - **Allow AirBridge through Windows Firewall** (only for all-users installs; private networks and your local subnet only)

   > _Screenshot placeholder: installer "Select Additional Tasks" page._

5. Click **Install**, then **Finish**. AirBridge opens and shows a QR code.
6. If Windows asks whether AirBridge may communicate on networks, allow **Private networks** only.

**Portable version:** unzip `AirBridge-…-win-x64-portable.zip` anywhere and run `AirBridge.exe`. Nothing is installed; your settings are still kept in your user profile.

**Uninstall:** Settings → Apps → Installed apps → AirBridge → Uninstall. The uninstaller closes AirBridge, removes the program, its startup entry and its firewall rule, and asks whether to delete settings, paired devices and logs. Files you received are never deleted.

## macOS

1. Download the `.dmg` for your Mac (Apple silicon: `osx-arm64`; Intel: `osx-x64`).
2. Open it and drag the **AirBridge** folder into **Applications**.

   > _Screenshot placeholder: the disk image window with the AirBridge folder._

3. Open **Terminal** and run:

   ```
   /Applications/AirBridge/airbridge
   ```

4. The first time, macOS may block it because it isn't signed. Open **System Settings → Privacy & Security**, find the message about "airbridge" and click **Allow Anyway**, then run it again. (Alternatively, remove the download quarantine: `xattr -dr com.apple.quarantine /Applications/AirBridge`.)
5. When macOS asks whether to allow incoming network connections, click **Allow**. If it asks to find devices on your local network, allow that too.
6. Scan the QR code shown in Terminal with your iPhone. When the phone shows a code, compare it with the code in Terminal and type `confirm 1`.

Type `help` for all commands. Press **Ctrl+C** to stop sharing and quit.

## Ubuntu

**Using the .deb package (recommended):**

```
sudo apt install ./airbridge_1.0.0_amd64.deb
airbridge
```

**Using the .tar.gz:**

```
tar -xzf AirBridge-1.0.0-linux-x64.tar.gz
./AirBridge/airbridge
```

If the ufw firewall is active, AirBridge prints the exact command to allow your local network (see the [firewall guide](firewall.md)). Then scan the QR code shown in the terminal, compare the codes and type `confirm 1`.

**Uninstall:** `sudo apt remove airbridge` (settings stay in `~/.config/airbridge`; delete that folder to remove them).

## iPhone

Nothing to install. Open the Camera, point it at the QR code and tap the link, or type the address shown on the computer into Safari.

> _Screenshot placeholder: iPhone Camera recognising the AirBridge QR code._

**Optional:** in Safari, tap **Share → Add to Home Screen** for a one-tap icon. It only works while you're on the same Wi-Fi as the computer.
