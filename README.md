# NeroVPN

NeroVPN is a Windows desktop VPN client built with WPF and .NET 8. It combines the NeroVPN UI shell with a Windows TUN path powered by `tun2socks` and Wintun, plus a proxy fallback for environments where adapter setup fails.

## Current Features

- Windows WPF desktop UI with NeroVPN branding.
- GoFly-style dark interface with splash screen, animated connect button, and server tabs.
- Separate GoFly and external server lists.
- Hidden endpoint display in the UI.
- Ping status with latency colors.
- Windows adapter mode through Wintun and `tun2socks`.
- Windows proxy fallback when TUN cannot attach.
- Public IP display.
- Live download/upload rates and total traffic counters.
- Traffic tab for active remote addresses.

## Repository Layout

```text
NeroVPN/
  Assets/                 App logo and icon
  Models/                 UI and traffic models
  Native/wintun.dll       Wintun runtime DLL
  Services/               Catalog, backend, proxy, TUN, telemetry services
  Tools/tun2socks.exe     tun2socks runtime
  MainWindow.xaml         Main WPF UI
  NeroVPN.csproj          .NET project
```

This GitHub-ready copy intentionally excludes APKs, decoded APK work folders, browser extension dumps, local downloads, `bin/`, and `obj/`.

## Requirements

- Windows 10/11 x64.
- .NET 8 SDK.
- Administrator privileges when running the app. The manifest requests elevation because Wintun, routes, DNS, and proxy settings require admin access.

## Build

From the repository root:

```powershell
dotnet build NeroVPN\NeroVPN.csproj
```

The debug output will be written to:

```text
NeroVPN\bin\Debug\net8.0-windows\
```

Run:

```powershell
.\NeroVPN\bin\Debug\net8.0-windows\NeroVPN.exe
```

## Runtime Notes

- `wintun.dll` must be copied next to `NeroVPN.exe`; the project file handles this.
- `tun2socks.exe` must be copied next to `NeroVPN.exe`; the project file handles this.
- If adapter mode fails, check `NeroVPN-tun2socks.log` in the app output folder.
- Some server sources are metadata-only until a Windows-compatible transport can be resolved.

## Publishing Checklist

Before making the repository public:

- Choose and add a project license.
- Review third-party binary redistribution requirements.
- Confirm the server-source integrations are allowed for your intended use.
- Do not commit APKs, decoded APKs, browser-extension dumps, personal logs, or build output.

## Third-Party Components

See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
