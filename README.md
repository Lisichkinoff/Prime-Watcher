# Prime Watcher

Prime Watcher monitors the battery levels of wireless peripherals on Windows. Battery indicators sit next to the system tray on the primary taskbar. Click the tray icon to open the device list. Right-click the tray icon for settings, updates, and exit. Pin a device to prioritize it on the taskbar and show its charge in the tray icon.

## Battery indicators

The taskbar indicators use the available space to the left of the tray. Select a monitor in **Settings → Battery indicators → Monitor**. When a secondary monitor has no available space next to its clock, the strip appears near the lower-right corner of its desktop. If you disconnect the selected monitor, the strip moves to the primary display and returns when the selected monitor is available again.

**Show over full-screen apps** keeps the strip above full-screen desktop windows, including borderless games. Turn it off to hide the strip on the display occupied by a full-screen app. Choose which devices or device types to show, whether to display readings beside icons, and whether to show one device per type. The preview in **Settings** updates as you change these options.

Select **Settings → Move strip** and drag the indicators to a new position. Releasing the strip saves its location and restores click-through, so apps beneath it receive mouse input. **Settings → Return to clock** restores the default position on the selected display. A green lightning bolt marks devices actively reporting that they are charging. Icons and charge values turn red at or below the low-battery threshold set in **Settings**. Controllers that report only battery levels turn red at the low and empty levels.

Use the up and down arrows in **Settings → Devices on the battery strip** to set the order. The strip gives earlier devices priority when space is limited. **Reset order** restores automatic ordering.

Prime Watcher saves the last battery reading and its timestamp for recognized devices with a stable identifier. The device list shows saved readings after a restart and replaces them when fresh data arrives. The taskbar can still show the last reading for a sleeping wireless mouse or keyboard in a muted color. A dash indicates that a battery reading is unavailable. Controllers that report a battery level display bars. For devices that report charging status, the panel shows when charging is in progress or complete.

Open **History** and select a device to see readings for the past 24 hours or seven days. Each reported battery has its own chart with charging marks and gaps for missing readings. Prime Watcher starts recording when it receives a reading from an identifiable device and keeps up to seven days of data locally.

Select **Configure** on a device to set its display name and low-battery threshold. Leave either field blank to use the device name or the global threshold. The **Diagnostics** tab shows the battery data source and a list of USB HID interfaces with VID/PID, HID usage, and receiver read results where available. **Save diagnostics** writes those details to a JSON file in the location you choose and omits raw device paths.

## Installation and updates

Download `PrimeWatcher-Setup.exe` from the [latest GitHub release](https://github.com/Lisichkinoff/Prime-Watcher/releases/latest). The x64 installer supports Windows 11 and Windows 10 LTSC 2021. It includes .NET and installs for the current user. Launching at sign-in can be disabled in settings. On first launch, Prime Watcher shows how to move its icon from the tray overflow menu to the area next to the clock.

After installation, Prime Watcher checks for stable releases at startup and once a day. It downloads updates in the background and retries after an hour if a check or download fails. **Settings → Updates** shows the installed version, download progress, and a short summary of changes when the update includes release notes. Downloaded updates apply the next time Prime Watcher starts. Select **Restart now** to apply one immediately. Device preferences and the last battery readings are stored in `%LOCALAPPDATA%\PrimeWatcherSettings`.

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

The Logitech G705 with a [LIGHTSPEED receiver](https://github.com/pwr-Solaar/Solaar/blob/master/lib/logitech_receiver/base_usb.py) (`046D:C547`) uses the long HID++ interface (`FF00/0002`). Prime Watcher checks Unified Battery and Battery Status. If only the receiver responds, the panel shows the receiver with the last known reading or an unavailable status. Wake the mouse and select **Diagnostics → Refresh** to retry.

DualSense and DualSense Edge report partial charge in 10-point ranges over USB and enhanced Bluetooth HID. Level 7 appears as **70–79%** on the strip, in the device list, in the tray tooltip and in diagnostics. The tray icon uses a fill gauge, the chart shows a band and the low-charge threshold uses the lower bound. A full-charge report gives **100%**. A percentage supplied by Windows or Bluetooth is retained if it agrees with the current HID range or no HID report is available. [PlayStation HID driver](https://github.com/torvalds/linux/blob/master/drivers/hid/hid-playstation.c)

Enhanced Bluetooth HID reports can affect games that use Windows DirectInput until the controller is turned off. **Settings → Controllers → DualSense compatibility mode** stops Prime Watcher from enabling the enhanced reports. Bluetooth battery levels are still available when Windows supplies them or the controller already sends enhanced reports. Power-cycle the controller to clear an existing enhanced-report session. [SDL enhanced reports documentation](https://wiki.libsdl.org/SDL3/SDL_HINT_JOYSTICK_ENHANCED_REPORTS)

Protocol references include [Bluetooth Battery Service](https://www.bluetooth.com/wp-content/uploads/Files/Specification/HTML/BAS_v1.1/out/en/index-en.html), [Windows charging state](https://learn.microsoft.com/en-us/windows/win32/properties/props-system-devices-chargingstate), [Logitech HID++](https://github.com/Logitech/cpg-docs/tree/master/hidpp20), [ASUS ROG Delta II HID battery reports](https://github.com/dvalfrid/rigstats/blob/main/docs/control-architecture.md#battery), [HyperX USB reports](https://github.com/HeyOkay/HaloBattery/blob/main/docs/protocols.md#hyperx-cloud-iii-s-wireless), [VGN USB reports](https://github.com/wushuai0802/myfinder-device-battery/issues/592), [VIA battery reports on the 36B0:3002 receiver](https://github.com/HeyOkay/HaloBattery/blob/main/docs/protocols.md#urx-core75-24-ghz), and [XInput battery information](https://learn.microsoft.com/en-us/windows/win32/api/xinput/ns-xinput-xinput_battery_information).

## Build and release

Run these commands on Windows with the .NET 10 SDK and PowerShell 7.

```powershell
dotnet build src/PrimeWatcher/PrimeWatcher.csproj -c Release
dotnet run --project tests/PrimeWatcher.Checks/PrimeWatcher.Checks.csproj -c Release
./scripts/package.ps1 -Version 1.0.12
```

The installer, update package, and release index go into `artifacts/release-1.0.12/`. Put up to three short bullets in `release-notes/1.0.12.md` for the in-app update summary. Add `release-notes/1.0.12.en.md` for the English GitHub release description. Pushing a version tag such as `v1.0.12` builds and publishes a stable GitHub release through GitHub Actions.

Run diagnostics to inspect detected devices and reported battery levels without opening the tray panel.

```powershell
Start-Process .\artifacts\publish-1.0.12\PrimeWatcher.exe -ArgumentList '--diagnostics', 'devices.json' -Wait
```

Prime Watcher records monitoring errors and unhandled .NET exceptions in `%LOCALAPPDATA%\PrimeWatcherSettings\errors.log`.
