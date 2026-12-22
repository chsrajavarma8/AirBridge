# Install guides

## Windows

1. Download **AirBridge-Setup.exe** from the [Releases page](https://github.com/chsrajavarma8/AirBridge/releases/latest).
2. Double-click it. If SmartScreen says "Windows protected your PC", click **More info → Run anyway**.

   > _Screenshot placeholder: SmartScreen dialog with "More info" highlighted._

3. Windows asks for administrator permission: click **Yes**. AirBridge is installed for all users of the PC, in Program Files. (If an older AirBridge was installed only for your account, Setup removes it first and keeps your settings and paired devices.)
4. Pick the options you want:
   - **Create a desktop shortcut**
   - **Start AirBridge when I sign in to Windows**
   - **Allow AirBridge through Windows Firewall** (on by default; private networks and your local network only, never Public)

   > _Screenshot placeholder: installer "Select Additional Tasks" page._

5. Click **Install**, then **Finish**. AirBridge opens and shows a QR code.
6. If Windows asks whether AirBridge may communicate on networks, allow **Private networks** only.

**Portable version:** unzip `AirBridge-…-win-x64-portable.zip` anywhere and run `AirBridge.exe`. Nothing is installed; your settings are still kept in your user profile.

**Uninstall:** Settings → Apps → Installed apps → AirBridge → Uninstall. The uninstaller closes AirBridge, removes the program, its startup entry and its firewall rule, and asks whether to delete settings, paired devices and logs. Files you received are never deleted.

## macOS

1. Download the `.dmg` for your Mac (Apple silicon: `osx-arm64`; Intel: `osx-x64`).
2. Open it and drag **AirBridge** onto **Applications**.

   > _Screenshot placeholder: the disk image window with AirBridge and the Applications folder._

3. Open **AirBridge** from Applications. The first time, macOS says it can't check the developer, because the app isn't signed with an Apple Developer ID: right-click **AirBridge**, choose **Open**, then **Open** again. (Or open **System Settings → Privacy & Security** and click **Open Anyway**.)
4. When macOS asks whether AirBridge may accept incoming network connections, or find devices on your local network, click **Allow**.
5. Scan the QR code in the AirBridge window with your iPhone. When the phone shows a code, check that the window shows the same code and click **Codes match – confirm**.

**Terminal version** (same features, for use over SSH): `/Applications/AirBridge.app/Contents/MacOS/AirBridge --terminal`. Type `help` for all commands.

**Uninstall:** drag AirBridge from Applications to the Bin. Settings stay in `~/Library/Application Support/AirBridge`; delete that folder to remove them.

## Ubuntu

**Using the .deb package (recommended):**

```
sudo apt install ./airbridge_1.1.1_amd64.deb
```

Then open **AirBridge** from the applications menu. For the terminal version, run `airbridge`.

**Using the .tar.gz:**

```
tar -xzf AirBridge-1.1.1-linux-x64.tar.gz
./AirBridge/AirBridge                 # the app
./AirBridge/airbridge-terminal        # or the terminal version
```

If the ufw firewall is active, AirBridge shows the exact commands to allow your local network, with a Copy button (see the [firewall guide](firewall.md)). It never runs `sudo` for you. Then scan the QR code, check that both screens show the same code and confirm.

Without a graphical desktop (for example over SSH), AirBridge starts the terminal version automatically.

**Uninstall:** `sudo apt remove airbridge` (settings stay in `~/.config/airbridge`; delete that folder to remove them).

## iPhone

Nothing to install. Open the Camera, point it at the QR code and tap the link, or type the address shown on the computer into Safari.

> _Screenshot placeholder: iPhone Camera recognising the AirBridge QR code._

**Optional:** in Safari, tap **Share → Add to Home Screen** for a one-tap icon. It only works while you're on the same Wi-Fi as the computer.
