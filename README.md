# Prime Watcher

Prime Watcher monitors the battery levels of wireless peripherals on Windows. Battery indicators sit next to the system tray on the primary taskbar. Click the tray icon to open the device list. Right-click the tray icon for settings, updates, and exit. Pin a device to prioritize it on the taskbar and show its charge in the tray icon.

## Tray panel

Open **Settings → General → Panel theme** to choose Dark, Light or Follow Windows. The default stays dark for existing installations. Windows high contrast takes precedence. The panel and tray menu follow the app theme. The strip preview follows the actual taskbar background.

The pinned device leads its group. Other cards keep their order across scans. Hover over a shortened name to see the full device name. On multi-battery headsets, each earbud and the case have separate labels. If one stops reporting, its saved reading shows its own age. The **⋯** menu has two independent actions. **Hide from list** moves the card to Hidden and **Remove from strip** changes taskbar visibility. Neither action mutes alerts.

## Battery indicators

The taskbar indicators use the available space to the left of the tray. They dock inside the taskbar when possible so that opening Start or Search keeps them in place. Select a monitor in **Settings → Strip → Monitor**. When a secondary monitor has no available space next to its clock, the strip appears near the lower-right corner of its desktop. If you disconnect the selected monitor, the strip moves to the primary display and returns when the selected monitor is available again.

**Show over full-screen apps** keeps the strip above full-screen desktop windows, including borderless games. Turn it off to hide the strip on the display occupied by a full-screen app. Choose which devices or device types to show, whether to display readings beside icons, and whether to show one device per type. The preview in **Settings** updates as you change these options.

Select **Settings → Strip → Move strip** and drag the indicators to a new position. Releasing the strip saves its location and restores click-through, so apps beneath it receive mouse input. **Settings → Strip → Return to clock** restores the default position on the selected display.

**Settings → Strip** adjusts icon size, text size and spacing. Choose **Icons only**, **Icons and charge** or **Large text** to change the value display while keeping custom colours, opacity, icon size and spacing. The live preview stays visible as you scroll through the strip or device selection settings. Change the colours for low, medium, high and charging states separately or disable the palette to keep the original low-charge warning. The per-device or global low threshold takes priority. Above that threshold, readings up to 50% are medium and the rest are high. A lightning bolt marks active charging. Saved readings are muted.

The transparency slider adjusts the whole taskbar indicator, including the icon, value and charging symbol, from fully visible (0%) to hidden (100%). Hover over a device to reveal it, including in icons-only mode. At or below its low threshold, the indicator remains fully visible regardless of the warning colour. High contrast also keeps indicators visible.

Use the up and down arrows in **Settings → Selection → Device order** to set the order. The strip gives earlier devices priority when space is limited. **Reset order** restores automatic ordering.

Prime Watcher saves the last battery reading and its timestamp for recognized devices with a stable identifier. The device list shows saved readings after a restart and replaces them when fresh data arrives. When a scan detects a disconnect, the device leaves the strip. A pinned device also gives way to the app icon in the tray. Its pin and position are restored when it reconnects. A dash indicates that a battery reading is unavailable. Controllers that report a battery level display bars. For devices that report charging status, the panel shows when charging is in progress or complete.

A wireless mouse can go to sleep between scans. Once Prime Watcher has read its charge through a dedicated USB receiver, the strip and pinned tray icon keep the last confirmed value in a muted colour while that receiver stays connected. A new reading restores the live display. Sleep leaves a gap in history and cannot trigger battery alerts. Some receivers give the same response when the mouse is switched off. In that case the saved value can remain until the receiver is unplugged. After a restart or unplug, the receiver needs a fresh reading before the mouse can reappear.

Select a device card to open its history. Use the refresh button at the top to request new readings. The **⋯** menu lets you pin, configure or hide a device. Hidden and offline cards appear in collapsible groups. Hiding a card leaves monitoring, alerts and the taskbar strip unchanged.

Manual refresh shows a pending state and the request time separately from the last measurement. A device that stops replying keeps its saved charge and the age of that reading. **Without readings** groups recognized wireless peripherals and dedicated receivers with no available charge. Wake the peripheral and select **Retry** to refresh the list. If the receiver has no supported profile, use **Open diagnostics** to inspect it.

Use **Unpin** in the tray menu even when the pinned device is unavailable. For anonymous XInput controllers, pinning and hiding a slot on the strip last only until disconnection or app exit. When multiple controllers cannot be matched to named devices, the app shows the reported XInput slot levels separately.

## Notifications

**Settings → General → Notifications** has a master switch for all notifications, including update notices. Alerts are enabled by default and kept quiet while a foreground app is full-screen. After leaving full-screen mode, battery alerts are rechecked against current readings. Turning off notifications does not disable background updates.

Use **⋯ → Configure** to mute an individual device, select the usual low threshold or warnings at 20%, 10% and 5%, enable a one-hour runtime warning, or choose a charging target of 80%, 90% or 100%. The default is the low threshold and a full-charge alert. Click a Windows battery notification and select the device to open its reminder controls. Low-battery and runtime warnings can be snoozed for one hour in the running app. Muting a device persists across restarts. XInput slots lack stable identities and use the global settings.

## Background monitoring

The panel and taskbar show readings as they arrive. A slow device keeps its previous indicator while its request is pending. Only completed scans can mark a device offline, open a gap in history or trigger a battery alert.

Prime Watcher checks for changes to USB interfaces on Windows device events, resume, manual refresh and a two-minute safety timer. After repeated missed replies from a dedicated mouse receiver, the app increases the interval between retries up to two minutes. Pointer movement prompts an earlier retry. Other receivers keep their regular polling interval.

## History

Long charts group measurements by screen pixel, preserving peaks, dips, charging transitions and gaps. Zooming and CSV export use the original measurements. The app saves changes in battery level immediately and batches timestamp-only writes to the last-readings file for up to one minute.

**History** shows 24 hours, 7, 30 or 90 days of local measurements. The app retains existing data and collects longer history over time. Each battery has a chart with green charging marks, gaps for missing readings and a dashed projection when a runtime estimate is available. Select a battery or view all parts. Each chart shows the last measurement and either the runtime estimate or a reason it is unavailable. Use the + and − buttons or Ctrl + mouse wheel to zoom. **Latest reading** brings the last point into view. **Reset zoom** or a double-click restores the whole period. Other devices can refresh without resetting the selected battery, zoom or scroll position. CSV export includes all batteries for the selected device and period, with separate lower and upper bounds for approximate readings.

Statistics cover the selected period. Discharge rate and projected full-battery runtime require at least 30 observed minutes and two drops totalling three percentage points. Gaps, charging and coarse levels are excluded. Observed time since charging, full-charge timestamps and charging sessions depend on reported measurements. Only sessions with both boundaries observed without gaps count towards mean charge duration.

Prime Watcher checks sudden percentage changes and increases without a charging signal against subsequent readings from the same source. During confirmation, the panel and timeline retain the previous reading and its timestamp. A repeated cached Bluetooth reading counts only once.

Readings older than ten minutes appear as saved values. A disputed reading cannot trigger a new battery alert. On multi-battery devices, each part keeps its own last reading and timestamp. The indicator uses the same battery for the percentage, colour and charging symbol.

**Devices** and **History** estimate remaining runtime from the last seven days of discharge for each battery. For mice, the app uses the median time per percentage point across complete discharge steps. At least three consistent intervals totalling an hour are required. Brief interruptions of up to two minutes are tolerated. Longer pauses at an unchanged level preserve earlier observed time while excluding the interruption. Changes during long gaps cannot establish a discharge rate. Other devices require 30 minutes of recorded discharge and two drops totalling at least three percentage points. The estimate assumes similar future use and excludes charging, stale readings and coarse levels or ranges.

Select **Configure** on a device to set its display name and low-battery threshold. Leave either field blank to use the device name or the global threshold.

## Diagnostics

The **Diagnostics** tab shows the source, last measurement and counters for the current process. Device requests count monitoring cycles for that device. A repeated cached value with the same observation time does not count as a new success. USB requests count attempted receiver probes, including timeouts and missing replies. A valid HID reply may still be filtered before it reaches the chart. The USB and device counters describe those two stages separately.

**Save diagnostics** exports a local JSON file with the app version, catalog models or generic labels, connection types, session counters, VID/PID, interface numbers, HID usage and probe results. It omits custom and Windows device names, connection identifiers, addresses and paths. The command-line report uses the same format and starts a separate one-scan session.

## Installation and updates

Download `PrimeWatcher-Setup.exe` from the [latest GitHub release](https://github.com/Lisichkinoff/Prime-Watcher/releases/latest). The x64 installer supports Windows 11 and Windows 10 LTSC 2021. It includes .NET and installs for the current user. Launching at sign-in can be disabled in settings. On first launch, Prime Watcher shows how to move its icon from the tray overflow menu to the area next to the clock.

After installation, Prime Watcher checks for stable releases at startup and once a day. It downloads updates in the background and retries after an hour if a check or download fails. **Settings → General → Updates** shows the installed version, download progress, and a short summary of changes when the update includes release notes. Downloaded updates apply the next time Prime Watcher starts. Select **Restart now** to apply one immediately. Device preferences and the last battery readings are stored in `%LOCALAPPDATA%\PrimeWatcherSettings`.

If a history file cannot be read at startup, Prime Watcher stores new measurements in a separate `.pending` file when possible and merges them after access returns. A `.bak` file holds the previous version after replacement. The app preserves malformed JSON in a separate `.corrupt` file and tries to load the backup. While settings are unreadable, changes to preferences and sign-in startup are suspended.

## Device support

The device list shows headsets, mice, keyboards, and controllers with current or saved battery readings. Some USB receivers expose only a generic interface to Windows. Identifying the attached device or reading its charge can require support for that receiver's protocol.

| Connection | Battery information |
| --- | --- |
| Bluetooth LE | Percentage and charging status when the Battery Service provides them. When a device reports multiple batteries, Prime Watcher displays their separate readings and labels. |
| Windows device properties | Percentage and charging status when the driver publishes them. This applies to headsets, mice, keyboards, and controllers. |
| Sony DualSense and DualSense Edge | Estimated battery percentage and charging status from HID reports over Bluetooth or USB. |
| USB receivers | Percentage and charging status for ASUS ROG Delta II, HyperX Cloud III S Wireless, VGN 2.4G Mouse (`3554:F503`), and compatible Logitech HID++ 2.0 devices. The VIA query for `36B0:3002` keyboards provides a percentage. |
| USB mouse | VGN Dragonfly F1 with USB HID ID `3554:F506` reports battery percentage and charging status. |
| XInput | Four battery levels for compatible wireless controllers. Prime Watcher shows a percentage when it is available separately through Windows or Bluetooth. |

### Experimental profiles

| Model | Connection and USB ID | HID page/usage | Battery data | Prime Watcher verification |
| --- | --- | --- | --- | --- |
| [VXE R1 Pro Max](https://github.com/HeyOkay/HaloBattery/blob/main/docs/protocols.md#pulsar-x2-v2-mini-pulsar-x2-crazylight-mini-atk-vxe-r1-se-vxe-r1-pro-max) | 2.4 GHz receiver `3554:F58A` | `FF02/0002` | Percentage and charging flag | Simulated reports |
| VXE R1 Pro Max | USB cable `3554:F58C` | `FF02/0002` | Percentage and charging flag | Simulated reports |
| [EPOMAKER Galaxy100](https://github.com/HeyOkay/HaloBattery/blob/main/docs/protocols.md#sonix-keyboard-dongles) | 2.4 GHz receiver `342D:E489`, interface 02 only | `FF60/0061` | Percentage only | Simulated reports |

Hardware verification on Windows is pending for both models. The receiver and cable keep separate histories when Windows assigns separate device identities. An idle receiver that stops responding drops off the strip while the cable is active. A zero in the Galaxy100 reply means the keyboard is unavailable.

### Other receiver profiles

The following profiles were added in 1.0.13. Results depend on the receiver firmware. They have been checked with sample reports and still need hardware verification.

| Receiver | Supported query |
| --- | --- |
| [HyperX Cloud III Wireless](https://github.com/LennardKittner/HyperHeadset/blob/main/src/devices/cloud_iii_wireless.rs) | Level and charging via `FF13/0001` on `03F0:05B7`, `03F0:0C9D` and `03F0:0FCC`. |
| [Logitech LIGHTSPEED](https://github.com/pwr-Solaar/Solaar/blob/master/lib/logitech_receiver/base_usb.py) | HID++ Unified Battery or Battery Status on `046D` receivers `C539`, `C53A`, `C53D`, `C53F`, `C541`, `C545` and `C54D`. |
| [SONiX keyboard receivers](https://github.com/HeyOkay/HaloBattery/blob/main/docs/protocols.md#sonix-keyboard-dongles) | Percentage only on CIDOO QK61 and QK104 Pro, EPOMAKER P75, Royal Kludge R75, NuPhy Air75 V2 and Halo75 V2. The tested QK75 `36B0:30CC` rejected this query and is excluded. |

For mice on supported Logitech USB receivers, Prime Watcher checks the [HID++ battery capabilities](https://github.com/torvalds/linux/blob/master/drivers/hid/hid-logitech-hidpp.c) before showing a percentage. Devices that provide only broad battery levels show those levels. The app ignores Windows battery properties on the receiver and checks low percentages twice. An abrupt drop into the low range needs three active scans over at least 25 seconds. A gradual discharge to 10% does not incur this delay.

The Logitech G705 with a [LIGHTSPEED receiver](https://github.com/pwr-Solaar/Solaar/blob/master/lib/logitech_receiver/base_usb.py) (`046D:C547`) uses the long HID++ interface (`FF00/0002`). When the mouse sleeps, the panel shows its last known reading and timestamp if available. Wake the mouse and select **Diagnostics → Refresh** to retry.

For wireless mice, Prime Watcher compares pointer positions at successive battery checks. If the pointer stays in place, an unexpected drop of more than five percentage points without a charging signal leaves the last confirmed reading on screen and a gap in history. A fresh measurement after movement can confirm the drop. The pointer position is kept only in memory and is shared across pointing devices.

DualSense and DualSense Edge report partial charge in 10-point ranges over USB and enhanced Bluetooth HID. Level 7 appears as **70–79%** on the strip, in the device list, in the tray tooltip and in diagnostics. The tray icon uses a fill gauge, the chart shows a band and the low-charge threshold uses the lower bound. A full-charge report gives **100%**. A percentage supplied by Windows or Bluetooth is retained if it agrees with the current HID range or no HID report is available. [PlayStation HID driver](https://github.com/torvalds/linux/blob/master/drivers/hid/hid-playstation.c)

Enhanced Bluetooth HID reports can affect games that use Windows DirectInput until the controller is turned off. **Settings → General → Controllers → DualSense compatibility mode** stops Prime Watcher from enabling the enhanced reports. Bluetooth battery levels are still available when Windows supplies them or the controller already sends enhanced reports. Power-cycle the controller to clear an existing enhanced-report session. [SDL enhanced reports documentation](https://wiki.libsdl.org/SDL3/SDL_HINT_JOYSTICK_ENHANCED_REPORTS)

Protocol references include [Bluetooth Battery Service](https://www.bluetooth.com/wp-content/uploads/Files/Specification/HTML/BAS_v1.1/out/en/index-en.html), [Windows charging state](https://learn.microsoft.com/en-us/windows/win32/properties/props-system-devices-chargingstate), [Logitech HID++](https://github.com/Logitech/cpg-docs/tree/master/hidpp20), [ASUS ROG Delta II HID battery reports](https://github.com/dvalfrid/rigstats/blob/main/docs/control-architecture.md#battery), [HyperX USB reports](https://github.com/HeyOkay/HaloBattery/blob/main/docs/protocols.md#hyperx-cloud-iii-s-wireless), [VGN USB reports](https://github.com/wushuai0802/myfinder-device-battery/issues/592), [VIA battery reports on the 36B0:3002 receiver](https://github.com/HeyOkay/HaloBattery/blob/main/docs/protocols.md#urx-core75-24-ghz), and [XInput battery information](https://learn.microsoft.com/en-us/windows/win32/api/xinput/ns-xinput-xinput_battery_information).

## Build and release

Run these commands on Windows with the .NET 10 SDK and PowerShell 7.

```powershell
dotnet build src/PrimeWatcher/PrimeWatcher.csproj -c Release
dotnet run --project tests/PrimeWatcher.Checks/PrimeWatcher.Checks.csproj -c Release
./scripts/package.ps1 -Version 1.2.0
```

For optional [performance measurements](tests/PrimeWatcher.Checks/PERFORMANCE-1.2.0.ru.md), run `dotnet run --project tests/PrimeWatcher.Checks -c Release -- --performance`. This uses simulated sources and temporary history files.

The installer, update package, and release index go into `artifacts/release-1.2.0/`. Put up to three short bullets in `release-notes/1.2.0.md` for the in-app update summary. Add `release-notes/1.2.0.en.md` for the English GitHub release description. Pushing a version tag such as `v1.2.0` builds and publishes a stable GitHub release through GitHub Actions.

Run diagnostics to inspect detected devices and reported battery levels without opening the tray panel.

```powershell
Start-Process .\artifacts\publish-1.2.0\PrimeWatcher.exe -ArgumentList '--diagnostics', 'devices.json' -Wait
```

Prime Watcher records monitoring errors and unhandled .NET exceptions in `%LOCALAPPDATA%\PrimeWatcherSettings\errors.log`.
