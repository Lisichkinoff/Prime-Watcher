# Prime Watcher

Prime Watcher monitors the battery levels of wireless peripherals on Windows. Battery indicators sit next to the system tray on the primary taskbar. Click the tray icon to open the device list. Right-click the tray icon for settings, updates, and exit. Pin a device to prioritize it on the taskbar and show its charge in the tray icon.

## Battery indicators

The taskbar indicators use the available space to the left of the tray. They hide when there is no room or when the taskbar is hidden. In **Settings**, turn off **Show over full-screen apps** to hide the indicators while a full-screen app is active, including borderless games that fill the screen. The option is on by default. New installations show multiple devices of the same type as space permits. You can also choose individual devices or entire device types, hide devices without a reading, limit the display to one device per type, or display icons without values.

Select **Settings → Move strip** and drag the indicators to a new position. Releasing the strip saves its location and restores click-through, so apps beneath it receive mouse input. **Settings → Return to clock** docks the strip again. The floating strip has a transparent background and shows the device icons and charge values. Icons and charge values turn red at or below the low-battery threshold set in **Settings**. Controllers that report only battery levels turn red at the low and empty levels.

Prime Watcher saves the last battery reading and its timestamp for recognized devices with a stable identifier. The device list shows saved readings after a restart and replaces them when fresh data arrives. The taskbar can still show the last reading for a sleeping wireless mouse or keyboard in a muted color. A dash indicates that a battery reading is unavailable. Controllers that report a battery level display bars. For devices that report charging status, the panel shows when charging is in progress or complete.

Select **Configure** on a device to set its display name and low-battery threshold. Leave either field blank to use the device name or the global threshold. The **Diagnostics** tab lists detected peripherals and their connection types, including devices without battery readings. Select **Copy diagnostics** to copy the report.

## Installation and updates

Download `PrimeWatcher-Setup.exe` from the [latest GitHub release](https://github.com/Lisichkinoff/Prime-Watcher/releases/latest). The x64 installer supports Windows 11 and Windows 10 LTSC 2021. It includes .NET and installs for the current user. Launching at sign-in can be disabled in settings. On first launch, Prime Watcher shows how to move its icon from the tray overflow menu to the area next to the clock.

After installation, Prime Watcher checks for stable releases at startup and once a day. It downloads updates in the background and retries after an hour if a check or download fails. **Settings → Updates** shows the installed version, download progress, and a short summary of changes when the update includes release notes. Downloaded updates apply the next time Prime Watcher starts. Select **Restart now** to apply one immediately. Device preferences and the last battery readings are stored in `%LOCALAPPDATA%\PrimeWatcherSettings`.

## Device support

The device list shows headsets, mice, keyboards, and controllers with current or saved battery readings. Some USB receivers expose only a generic interface to Windows. Identifying the attached device or reading its charge can require support for that receiver's protocol.

| Connection | Battery information |
| --- | --- |
| Bluetooth LE | Percentage from the Battery Service. When a device reports multiple batteries, Prime Watcher displays their separate readings and labels. |
| Bluetooth Classic and HID | Percentage when Windows or the device driver provides it. |
| Sony DualSense and DualSense Edge | Estimated battery percentage from the controller over Bluetooth or USB. |
| USB receivers | ASUS ROG Delta II, HyperX Cloud III S Wireless, VGN 2.4G Mouse (`3554:F503`), compatible Logitech HID++ 2.0 devices, and keyboards with a `36B0:3002` receiver whose firmware reports a battery percentage through VIA. Other receivers depend on the driver. |
| XInput | Four battery levels for compatible wireless controllers. Prime Watcher shows a percentage when it is available separately through Windows or Bluetooth. |

Bluetooth battery readings on DualSense require enhanced HID reports. This mode can affect games that use Windows DirectInput until the controller is turned off. [SDL enhanced reports documentation](https://wiki.libsdl.org/SDL3/SDL_HINT_JOYSTICK_ENHANCED_REPORTS)

Protocol references include [Bluetooth Battery Service](https://www.bluetooth.com/wp-content/uploads/Files/Specification/HTML/BAS_v1.1/out/en/index-en.html), [Logitech HID++](https://github.com/Logitech/cpg-docs/tree/master/hidpp20), [ASUS ROG Delta II HID battery reports](https://github.com/dvalfrid/rigstats/blob/main/docs/control-architecture.md#battery), [HyperX USB reports](https://github.com/Sapd/HeadsetControl/issues/486), [VGN USB reports](https://github.com/wushuai0802/myfinder-device-battery/issues/592), [VIA battery reports on the 36B0:3002 receiver](https://github.com/HeyOkay/HaloBattery/blob/main/docs/protocols.md#urx-core75-24-ghz), and [XInput battery information](https://learn.microsoft.com/en-us/windows/win32/api/xinput/ns-xinput-xinput_battery_information).

## Build and release

Run these commands on Windows with the .NET 10 SDK and PowerShell 7.

```powershell
dotnet build src/PrimeWatcher/PrimeWatcher.csproj -c Release
./scripts/package.ps1 -Version 1.0.8
```

The installer, update package, and release index go into `artifacts/release-1.0.8/`. Put up to three short bullets in `release-notes/1.0.8.md` to show the changes in the app before applying the update. Pushing a version tag such as `v1.0.8` builds and publishes a stable GitHub release through GitHub Actions.

Run diagnostics to inspect detected devices and reported battery levels without opening the tray panel.

```powershell
Start-Process .\artifacts\publish-1.0.8\PrimeWatcher.exe -ArgumentList '--diagnostics', 'devices.json' -Wait
```

Prime Watcher records monitoring errors and unhandled .NET exceptions in `%LOCALAPPDATA%\PrimeWatcherSettings\errors.log`.
