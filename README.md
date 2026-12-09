# Conduit

A native Windows 11 download manager built from scratch with **.NET 10**, **WinUI 3** (Windows App SDK 2.7), and **MonoTorrent**. Conduit supports high-throughput multi-connection HTTP/HTTPS downloads with dynamic work-stealing as well as BitTorrent (`.torrent` files and `magnet:` links).

## Features

- **Multi-Connection HTTP/HTTPS Engine (`Conduit.Core`)**
  - Uses `SocketsHttpHandler` with HTTP/3 and HTTP/2 negotiation (`HttpVersion.Version30` / `RequestVersionOrLower`).
  - Up to 16 parallel byte-range connections per download with **dynamic work-stealing** (fast workers split remaining >512 KB ranges from slower segments).
  - **Zero-merge disk I/O:** Pre-allocates the target file once and writes directly to exact byte offsets via `RandomAccess.WriteAsync` with pooled `ArrayPool<byte>.Shared` buffers.
  - Automatic fallback to single-stream downloads for servers without `Accept-Ranges` or `Content-Length`.
  - Exponential backoff with jitter (up to 5 retries per segment) and `ETag` / `Last-Modified` / `416` validation on resume.
  - Atomic JSON persistence (`%LocalAppData%\Conduit\`) with `.conduit.state` checkpoints for clean pause/resume across app restarts.
  - Global token-bucket bandwidth limiter.
- **BitTorrent Support (`MonoTorrent 3.0.2`)**
  - Download from `.torrent` files or `magnet:?` links (with DHT, PEX, Local Peer Discovery, and UPnP/NAT-PMP port forwarding).
  - Live piece-map visualization rendered in the same `SegmentProgressBar` control.
  - Configurable DHT, post-completion seeding, and upload speed caps.
- **Native Windows 11 Fluent UI (`Conduit.App`)**
  - `MicaBackdrop`, custom `TitleBar` with live search, and responsive `NavigationView` (**All Downloads**, **Active** badge, **Completed**, **Settings**).
  - **Add Download** dialog (`Ctrl+N`) with clipboard auto-fill, live metadata probing, folder picker, connection slider, custom HTTP headers, and `.torrent` file picker.
  - Drag-and-drop support for URLs, magnet links, and `.torrent` files.
  - Optional non-intrusive clipboard monitoring banner (`InfoBar`) and native Windows 11 completion toast notifications.

## Repository Layout

```text
Conduit.sln
├── src/
│   ├── Conduit.Core/          # .NET 10 class library (HTTP + BitTorrent engines, zero UI dependencies)
│   └── Conduit.App/           # WinUI 3 packaged MSIX application
└── tests/
    └── Conduit.Core.Tests/    # xUnit integration tests (in-process Kestrel HTTP server & local BitTorrent seeder)
```

## Prerequisites

- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [WinApp CLI (`winapp`)](https://github.com/microsoft/WinAppCli)

## Build & Test

Run the automated HTTP + BitTorrent integration test suite:

```powershell
dotnet test tests/Conduit.Core.Tests/Conduit.Core.Tests.csproj
```

Build the full solution:

```powershell
dotnet build Conduit.sln -p:Platform=x64
```

## Run & Package

Launch Conduit with MSIX package identity during development:

```powershell
cd src/Conduit.App
winapp run . --devtools off
```

Create and install a signed Release MSIX package:

```powershell
cd src/Conduit.App

# One-time certificate setup (install requires Administrator PowerShell)
winapp cert generate --publisher "CN=AppPublisher"
winapp cert install devcert.pfx

# Package, sign, and install
winapp package .\Conduit.App.csproj -c Release --cert devcert.pfx
Add-AppxPackage .\Conduit.App_1.0.0.0_x64.msix
```
