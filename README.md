# Zync

**Zync** is a cross-platform, QR-based peer-to-peer content sharing app built with **.NET 10** and **.NET MAUI** for **Windows** and **Android**.

Display a one-time QR code on the receiving device, scan it from the sending device, approve the incoming batch, and transfer files, images, links, or text directly over your local Wi-Fi or hotspot—with **SHA-256** integrity verification and automatic session termination.

---

## Key Features

* **Zero-Config Same-Wi-Fi Transfer**: Each `Zync.Client` embeds a lightweight TCP peer server (`PeerTransportService`)—no separate background server needed for local Wi-Fi or hotspot transfers.
* **Two-Way Support (PC ↔ Phone)**:
  * **Send**: Choose **Send files**, **Send images**, or **Send link / text** directly from the home screen.
  * **Receive**: Tap **Receive content** → **Start receiving** to generate a single-use QR code.
* **Camera QR Scanning on Both Platforms**:
  * **Android**: Camera QR scanning via `ZXing.Net.Maui.Controls`.
  * **Windows**: Live laptop webcam QR scanning via `Windows.Media.Capture` + `ZXing.Net`.
* **Security & Reliability**:
  * Fixed roles per session (QR display = Receiver, QR scan = Sender).
  * Single-use QR tokens invalidated immediately once paired.
  * Explicit receiver approval (**Accept** / **Decline**) before transfer begins.
  * Streaming 256 KB chunked transfer (no large files loaded into RAM) with per-item **SHA-256** verification.
  * Live transfer progress and **MB/s** speed readout.
  * **Save all...** folder picker on Windows and native share/export on Android.
  * Automatic session closure and cleanup after batch verification.

---

## Project Structure

```text
Zync/
├── Zync.Client/        # .NET 10 MAUI app (Android & Windows)
│   ├── Services/       # PeerTransportService, QrService, FileSelectionService, StorageService, SessionService
│   ├── ViewModels/     # HomeViewModel, SendViewModel, ReceiveViewModel, QrScannerViewModel
│   └── Views/          # HomePage, SendPage, ReceivePage, QrScannerPage
├── Zync.Contracts/     # Shared .NET 10 enums & DTOs (TransferItem, TransferBatch, QrSessionPayload, etc.)
└── Zync.Server/        # ASP.NET Core SignalR/HTTP relay (reserved for future cross-network support)
```

---

## Build & Run

### Prerequisites
* [.NET 10 SDK](https://dotnet.microsoft.com/)
* .NET MAUI workloads (`dotnet workload install maui`)

### Run on Windows
```powershell
dotnet build Zync.Client\Zync.Client.csproj -f net10.0-windows10.0.19041.0
```

### Run on Android (USB Debugging enabled)
```powershell
dotnet build Zync.Client\Zync.Client.csproj -t:Run -f net10.0-android
```

---

## Publish

### Android APK (Release)
```powershell
dotnet publish Zync.Client\Zync.Client.csproj -f net10.0-android -c Release -p:AndroidPackageFormat=apk
```
Output: `Zync.Client\bin\Release\net10.0-android\publish\`

### Windows (Release)
```powershell
dotnet publish Zync.Client\Zync.Client.csproj -f net10.0-windows10.0.19041.0 -c Release
```
Output: `Zync.Client\bin\Release\net10.0-windows10.0.19041.0\win-x64\publish\`
