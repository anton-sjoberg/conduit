# Project Brief: FluxDL (Modern High-Performance Windows Download Manager)

## Objective
Build **FluxDL**, a native Windows 11 Fluent Design download manager written cleanly from scratch in C# / .NET 10 and WinUI 3. It must match or beat Internet Download Manager (IDM) in real-world HTTP/HTTPS download throughput while providing a fast, minimal, modern UI and zero legacy bloat.

## Strict Non-Goals (Do Not Build)
- No browser extensions or native messaging hosts.
- No FTP, BitTorrent, media-stream sniffers, or dial-up/legacy schedulers.
- No SQLite or EF Core (use atomic JSON persistence with `System.Text.Json`).
- No third-party UI control libraries that risk breaking Windows App SDK 2.7 builds (stick strictly to native WinUI 3 controls and `CommunityToolkit.Mvvm`).

## Tech Stack & Target Environment
- **OS Target:** Modern Windows 11/10 x64 (`net10.0-windows10.0.22621.0` or higher matching the template).
- **SDKs:** .NET 10 LTS SDK, Windows App SDK 2.7.0 (stable), `winapp` CLI.
- **Libraries:** `CommunityToolkit.Mvvm` (8.4.2), `Microsoft.Extensions.DependencyInjection`.
- **Code Style:** Clean, modular, modern C# (nullable reference types enabled, file-scoped namespaces, async/await with `CancellationToken` propagation throughout). Keep code self-documenting and avoid redundant inline comments.

## Repository Layout
Use `winapp new` to scaffold the WinUI app first so the manifest, packaging, and project file are guaranteed valid, then wire it into a multi-project solution:

```text
FluxDL.sln
├── src/
│   ├── FluxDL.Core/          (net10.0 class library: zero UI dependencies)
│   └── FluxDL.App/           (WinUI 3 packaged app scaffolded via winapp CLI)
└── tests/
    └── FluxDL.Core.Tests/    (xUnit + Microsoft.AspNetCore.App Kestrel test server)
```

## Phase 1: Core Engine Specification (`FluxDL.Core`)

### 1. Networking (`SocketsHttpHandler` + `HttpClient`)
- Configure a shared `SocketsHttpHandler` with:
  - `MaxConnectionsPerServer = 32`
  - `AutomaticDecompression = DecompressionMethods.None` (never corrupt raw compressed archives or distort `Content-Length` byte offsets)
  - `PooledConnectionLifetime = TimeSpan.FromMinutes(10)`
  - `AllowAutoRedirect = true` (capture final resolved URL and filename)
- Enable HTTP/2 and HTTP/3 negotiation (`HttpVersion.Version30` with `HttpVersionPolicy.RequestVersionOrLower`).
- Probe target URL via `HEAD` (falling back to `GET` with `Range: bytes=0-0` if `HEAD` returns `405` or omits headers) to determine:
  - Total file size (`Content-Length` or `Content-Range` total)
  - Range support (`Accept-Ranges: bytes` or `206 Partial Content` on probe)
  - Safe resolved filename (prioritize `Content-Disposition` UTF-8 `filename*` / `filename`, then URL path segment, sanitized against Windows reserved characters and path traversal)
  - `ETag` / `Last-Modified` validators for safe resume checks

### 2. Multi-Connection Dynamic Work-Stealing Scheduler
- Configurable default: **8 connections** per download (user-adjustable 1 to 16), plus configurable max concurrent downloads (default 3) and optional global speed cap (bytes/sec using a token bucket rate limiter).
- If the server supports byte ranges and the file is larger than 1 MB:
  - Split `[0, totalBytes - 1]` into `N` initial segments.
  - **Dynamic Work-Stealing:** Whenever a worker completes its assigned segment, acquire a lightweight `Lock` over the download's segment table, locate the active worker with the largest remaining byte count, and if that remaining work exceeds `512 KB`, cap the donor segment's `EndOffset` at the midpoint and spawn a new segment for `[midpoint + 1, oldEndOffset]`.
  - Workers must stop cleanly as soon as their `CurrentOffset > EndOffset` (updated dynamically under lock or via volatile/Interlocked reads) without wasting bandwidth.
- If the server does not support byte ranges or total size is unknown:
  - Gracefully fall back to a single streaming connection without crashing.
- **Resilience:**
  - Exponential backoff with jitter (up to 5 retries per segment) for transient `HttpRequestException`, timeouts, or `5xx` / `429` responses.
  - If a server returns `416` or mismatched `ETag` on resume, surface a clear restart option instead of silently corrupting the file.

### 3. Zero-Merge Disk I/O & Atomic Persistence
- Open the target file once with a single `SafeFileHandle` (`File.OpenHandle(tempPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess)`).
- Pre-allocate disk space upfront (`RandomAccess.SetLength(handle, totalBytes)`) after verifying available free space on the target volume (`DriveInfo`).
- Each segment worker reads from the response stream using pooled buffers (`ArrayPool<byte>.Shared`, 64 KB to 128 KB chunks) and writes directly to its exact byte offset via `RandomAccess.WriteAsync(handle, memory, fileOffset, ct)`.
- Download into `<filename>.fluxdl` and atomically rename to `<filename>` on completion (auto-deduplicating colliding filenames as `name (1).ext`).
- **Checkpointing:** Write a compact sidecar state file (`<filename>.fluxdl.state` via temp-file + `File.Move(..., overwrite: true)`) every 500 ms and on pause/shutdown so app restarts resume cleanly.
- Maintain a persistent download catalog in `%LocalAppData%\FluxDL\history.json` (and settings in `settings.json`).

### 4. Telemetry
- Expose lock-free thread-safe snapshots for each download:
  - State (`Queued`, `Probing`, `Downloading`, `Paused`, `Completed`, `Failed`, `Canceled`)
  - `BytesDownloaded`, `TotalBytes`, `ProgressRatio`
  - Smoothed download speed (1-second sliding window / EMA) and ETA
  - Live per-segment progress array (`StartOffset`, `CurrentOffset`, `EndOffset`, `IsActive`) for real-time visual rendering

## Phase 2: Verification Harness (`FluxDL.Core.Tests`)
Before building the UI, create an automated xUnit test suite hosting a real in-process ASP.NET Core Kestrel HTTP server on a random loopback port that tests:
1. **Multi-segment integrity:** Download a deterministic 16 MB random payload with 8 connections and verify exact SHA-256 hash match.
2. **Dynamic work-stealing:** Deliberately throttle one byte range on the test server and prove that completed fast workers steal work from the slow range and finish with an exact SHA-256 match.
3. **Pause, persist, and resume:** Pause mid-download, dispose the engine, reload state from disk, resume to completion, and verify SHA-256 hash match.
4. **Non-range server fallback:** Serve a file without `Accept-Ranges` and without `Content-Length`, verifying single-stream completion and hash match.
5. **Transient failure recovery:** Force connection drops / HTTP 503 on initial attempts for one segment and verify automatic retry succeeds cleanly.

All tests in `dotnet test` must pass before moving to Phase 3.

## Phase 3: WinUI 3 Fluent App (`FluxDL.App`)

### Visual & UX Direction
- **Windowing:** Native `MicaBackdrop`, `ExtendsContentIntoTitleBar = true`, custom title bar with app icon/name and search box, persistent window size/position.
- **Navigation (`NavigationView`):**
  - **All Downloads**
  - **Active** (badge count of active downloads)
  - **Completed**
  - **Settings** (footer item)
- **Top Command Bar / Quick Actions:**
  - Primary accent **Add Download** button (`Ctrl+N`) opening a clean `ContentDialog` with:
    - URL input (auto-populated if clipboard contains a valid `http://` or `https://` URL)
    - Live metadata probe preview (resolved filename, file size, range support badge)
    - Save folder picker (`FolderPicker` wired with `InitializeWithWindow`), custom filename override, connection count slider (1 to 16), and optional custom headers (e.g., `Referer` / `User-Agent` / `Cookie`)
  - **Pause All** / **Resume All** / **Clear Completed** buttons.
  - **Drag-and-drop** URL support anywhere on the main window.
  - **Optional Clipboard Watcher** toggle in Settings that shows a non-intrusive `InfoBar` banner ("URL detected in clipboard: Download?") rather than jarring modal popups.
- **Download Item Cards (Virtualized `ListView`):**
  - Clean Fluent card layout with file-type icon, filename, source host, status badge, speed (MB/s), ETA, downloaded/total size, and inline action buttons (Pause/Resume, Cancel, Open File, Open Containing Folder, Copy URL, Remove).
  - **Per-Segment Progress Visualizer:** Build a lightweight custom `UserControl` (`SegmentProgressBar`) using a WinUI `Grid` / `Canvas` that renders each segment's exact byte range proportionally across the bar width with subtle Fluent accent fills, visually showing dynamic work-stealing in real time.
  - **Smooth High-Refresh UI Updates:** Do NOT raise `INotifyPropertyChanged` on every network read. Run a single `200 ms` `DispatcherQueueTimer` that pulls lightweight snapshots from active `FluxDL.Core` tasks and updates bound ViewModels cleanly on the UI thread.
- **Settings Page:**
  - Default download directory
  - Default connections per download (1 to 16, default 8)
  - Max concurrent downloads (1 to 10, default 3)
  - Global bandwidth limit toggle + MB/s `NumberBox`
  - Clipboard URL monitoring toggle
  - Theme selector (System / Light / Dark)
- **System Integration:**
  - Native Windows App SDK toast notification (`AppNotificationManager`) when a download finishes, with "Open file" and "Open folder" actions.

## Execution Workflow & Self-Verification Loop
Follow these steps strictly in order:
1. **Scaffold:** Run `winapp new --name FluxDL.App --template winui-navview --use-defaults` inside `src/`, verify the generated `.csproj` and `Package.appxmanifest`, then create `FluxDL.sln`, `src/FluxDL.Core`, and `tests/FluxDL.Core.Tests`.
2. **Build Core & Tests:** Implement `FluxDL.Core` and `FluxDL.Core.Tests`. Run `dotnet test` and fix any failures until 100% of tests pass.
3. **Build UI:** Implement `FluxDL.App` wiring DI, ViewModels, `SegmentProgressBar`, `AddDownloadDialog`, `SettingsPage`, and main `DownloadsPage`.
4. **Compile & Launch Verification:** Build the entire solution (`dotnet build` / `winapp run` in `src/FluxDL.App`). Fix any XAML compiler, `x:Bind`, or packaging errors until the app launches cleanly with zero unhandled exceptions.
5. **Live UI Smoke Test:** While the app is running, use `winapp ui` (or inspect launch logs if headless) to verify the main window renders, navigation items are accessible, and the Add Download dialog opens cleanly.
6. **Final Report:** Summarize the architecture, test results (including measured local throughput and SHA-256 test outcomes), and exact commands to run or package the app (`winapp run` and `winapp pack`).