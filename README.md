# TrayPulse

TrayPulse puts live CPU, memory, disk activity, network traffic, GPU, and system drive usage next to the clock in Windows 11. Choose which indicators appear in the system tray and see recent trends in the live monitor.

![TrayPulse live monitor showing six resource charts with keyboard focus on the Memory tray switch](docs/screenshots/live-monitor.png)

## Install

**Requires Windows 11 x64.** The portable package includes the .NET runtime.

1. Download the `win-x64` ZIP from the [latest release](https://github.com/whitepawn23/tray-pulse/releases/latest).
2. Extract it to a folder you want to keep and run `TrayPulse.exe`.
3. Turn on **Show in tray** in TrayPulse for each metric you want to display.
4. Right-click the taskbar, open **Taskbar settings → Other system tray icons**, and turn on each TrayPulse indicator you want next to the clock. You can also drag it from the hidden icons menu next to the clock.

If you move `TrayPulse.exe` to a different folder, Windows may create new tray entries. Check the hidden icons menu while the new copy is running so you can place its active indicators.

## Use

![Disk activity, memory, and CPU indicators in the Windows system tray, enlarged for readability](docs/screenshots/tray-indicators.png)

- Hover over an indicator for its readings. Click it to open the live monitor.
- Set **Refresh every** to 1, 2, or 5 seconds. Each chart shows the latest 60 readings.
- Enable **Start with Windows** to run TrayPulse in the background when you sign in.

## Build from source

On Windows, use the .NET 10 SDK or later. Run this command from the repository root in PowerShell.

```powershell
dotnet publish .\TrayPulse.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=None -o .\dist\publish
```

The executable is published to `dist/publish/TrayPulse.exe`.
