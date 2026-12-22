# Firewall guides

AirBridge never changes your firewall silently and never asks for more than it needs: incoming connections from **your local network only**, on the AirBridge port (8765 by default; the app shows the actual port).

## Windows

**What AirBridge does:** the installer (for all-users installs) or the **Allow through firewall** button in the app creates **one** rule:

- for the AirBridge program only;
- for **Private** networks only — never Public;
- from your **local subnet** only.

Creating it again replaces the old rule (no duplicates), and uninstalling removes it.

**Check the network type:** Settings → Network & internet → Wi-Fi → (your network) → **Network profile type: Private network**. If it says Public, AirBridge shows a warning, and Windows blocks incoming connections. Only choose Private for networks you trust (home, your own hotspot).

**Do it yourself (administrator PowerShell):**

```powershell
New-NetFirewallRule -DisplayName "AirBridge" -Direction Inbound -Action Allow -Protocol TCP `
  -Program "C:\Program Files\AirBridge\AirBridge.exe" -Profile Private -RemoteAddress LocalSubnet
```

Remove it:

```powershell
Remove-NetFirewallRule -DisplayName "AirBridge"
```

The same with `netsh`:

```
netsh advfirewall firewall add rule name="AirBridge" dir=in action=allow protocol=TCP program="C:\Program Files\AirBridge\AirBridge.exe" profile=private remoteip=localsubnet
netsh advfirewall firewall delete rule name="AirBridge"
```

(Versions before 1.1.1 could be installed for one account only, in `%LOCALAPPDATA%\Programs\AirBridge\AirBridge.exe`. Setup 1.1.1 and later replaces such a copy with one in Program Files.)

## macOS

macOS has an Application Firewall, which is off by default.

Check whether it is on:

```
/usr/libexec/ApplicationFirewall/socketfilterfw --getglobalstate
```

If it is on, allow AirBridge (the commands need your password):

```
sudo /usr/libexec/ApplicationFirewall/socketfilterfw --add /Applications/AirBridge.app
sudo /usr/libexec/ApplicationFirewall/socketfilterfw --unblockapp /Applications/AirBridge.app
```

Remove it again:

```
sudo /usr/libexec/ApplicationFirewall/socketfilterfw --remove /Applications/AirBridge.app
```

Also allow **Local Network** access for AirBridge: System Settings → Privacy & Security → Local Network. (If you use the terminal version, allow it for your terminal app instead.)

The AirBridge window shows these commands with the exact path of your copy and a Copy button. In the terminal version, type `firewall`.

## Ubuntu (ufw)

Check whether ufw is active:

```
sudo ufw status
```

If it says `Status: active`, allow your local network to reach AirBridge's port. AirBridge prints this command with **your** subnet and port when it starts; a typical home network looks like this:

```
sudo ufw allow from 192.168.1.0/24 to any port 8765 proto tcp
```

Remove it later:

```
sudo ufw delete allow from 192.168.1.0/24 to any port 8765 proto tcp
```

Using **firewalld** instead (Fedora and others):

```
sudo firewall-cmd --add-rich-rule='rule family="ipv4" source address="192.168.1.0/24" port port="8765" protocol="tcp" accept'
```

AirBridge never runs `sudo` for you.

## Your router

Nothing to change. Do **not** forward AirBridge's port to the internet — AirBridge refuses connections from public addresses anyway.
