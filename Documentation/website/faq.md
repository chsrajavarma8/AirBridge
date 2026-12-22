# Frequently asked questions

**1. Is AirBridge free?**
Yes. It is free and open source under the MIT License.

**2. Do I need an account?**
No. There is no sign-up, sign-in or account of any kind.

**3. Does AirBridge upload my files to the internet?**
No. Files go directly between your devices over your local Wi-Fi. They never leave your network.

**4. Do I need internet access?**
No. Only a shared Wi-Fi network. It works even when the internet is down.

**5. Do I need to install an app on my iPhone?**
No. AirBridge opens in Safari when you scan the QR code. You can add it to your Home Screen if you like.

**6. Are my files encrypted?**
Yes, by default. File contents and names are encrypted end to end between your devices, and both screens show "Encrypted".

**7. Why should I compare the 6-digit code?**
Matching codes prove that your phone is talking to your computer and nobody is in between. If they don't match, cancel.

**8. Can other people on my Wi-Fi see my files?**
Not while encryption is on. They can only see that encrypted data is moving between two devices.

**9. Can someone else connect to my computer?**
Only by pairing, which needs you to confirm a matching code on the computer. You can also turn off new pairings, forget devices, and require approval for every connection.

**10. Are photos and videos compressed?**
Never. Files are sent exactly as they are, and every file is checked when it arrives.

**11. Is there a file size limit?**
Phone to computer: no practical limit — files are streamed. Computer to phone: encrypted files must fit the phone browser's memory (512 MB by default, adjustable).

**12. Does AirBridge keep a history of my transfers?**
No. Progress is shown while a transfer runs and then disappears.

**13. Where are received files saved?**
On the computer, in the folder you choose (by default *Downloads › AirBridge*). On the iPhone, wherever you save them from Safari (Files or Photos).

**14. What happens if a file already exists?**
AirBridge never overwrites silently. It asks, or saves a numbered copy such as *photo (1).jpg*.

**15. Does it work with Android phones?**
AirBridge is designed and tested for iPhone with Safari. Other phone browsers are not officially supported yet.

**16. Does it work on macOS and Linux?**
Yes. AirBridge for macOS and Ubuntu is a desktop app with the same security: the QR code, pairing code, sending, devices and settings are all in its window. It can also run in a terminal (for example over SSH).

**17. Why does Windows say "Windows protected your PC"?**
The download isn't signed with a paid certificate yet. Check the file against `checksums.txt`, then choose **More info → Run anyway**.

**18. Does AirBridge collect any data about me?**
No. There is no analytics, tracking or telemetry. Nothing is sent to the developer.

**19. How do I stop sharing quickly?**
Click **Stop Sharing** (or use the tray menu). Every connection and transfer ends immediately.

**20. How do I remove a phone?**
Settings → Security → Paired devices → **Forget**, or **Disconnect all**. The phone must pair again to connect.

**21. Can I use AirBridge on public Wi-Fi?**
It's not recommended, and many public networks block it anyway. Use your home Wi-Fi or your phone's hotspot.

**22. Is the source code available?**
Yes: https://github.com/chsrajavarma8/AirBridge
