# WebBlocker

A personal website blocker with daily time limits, for Windows and Android. No browser extensions.

- **Windows** (Chrome, Firefox, Opera GX, including private windows): a background service blocks sites
  through the hosts file; a tray app reads the address bar to count time per site and enforce daily limits.
  Commands: `webblocker help`, or `weblock` for a menu. History and charts: `webblocker dashboard`.
- **Android** (every browser and app): a local VPN answers blocked sites' DNS lookups with "no such site";
  an accessibility service counts time in Chrome and Firefox for daily limits.
- **Getting around a block** is possible but tedious: loosening anything means typing a long random text
  by hand, then waiting 5 minutes. The text gets longer each time that day.
- **Days start at 6 AM**, so late-night browsing counts toward the evening before.
- **Sync** (optional): the PC and phone share their site lists through [ntfy.sh](https://ntfy.sh),
  encrypted with a pairing code (`webblocker sync new`, then type the code in the phone app).

## Build

- Windows: .NET 10 SDK, then `.\build.ps1` and `.\artifacts\WebBlocker\webblocker.exe install`.
- Android: JDK 17 and the Android SDK, then `android\gradlew.bat assembleDebug`.
- Android releases: `.\release.ps1 "notes"` publishes a signed APK as a GitHub release.
  Install and update it on the phone with [Obtainium](https://github.com/ImranR98/Obtainium), pointed at this repository.
