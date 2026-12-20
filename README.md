# ESC/POS Thermal Printer Emulator v2 (WPF / .NET 8)

## What's New in v2
- **Real Scannable QR Codes (`GS ( k`)**: Uses `QRCoder` (`1.6.0`) to render crisp, pixel-accurate QR matrices with configurable module size and error correction level (`L/M/Q/H`).
- **Proper Image Rendering (`GS v 0` & `ESC *`)**: Supports both modern raster bit images (`GS v 0`) and legacy 8-dot/24-dot bit images (`ESC *`) rendered with `NearestNeighbor` scaling for sharp thermal pixels.
- **Proper Text Scaling & Layout**: Non-uniform scaling (`GS !`) now renders true double-width / double-height text using `LayoutTransform` instead of clamping to the larger axis.

## Quick Start
1. Extract this archive.
2. Open `EscPosEmulator.sln` in Visual Studio 2022 (NuGet will automatically restore `QRCoder` and `System.Text.Encoding.CodePages`), or run:
   ```bash
   dotnet run --project EscPosEmulator
   ```
3. Click **Start Server** to listen on TCP port `9100`, or click **Send Test Receipt (Image + QR)** to preview all features immediately.
