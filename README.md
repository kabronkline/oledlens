# OledLens

**OledLens** is a native Windows 11 WPF + DirectWrite utility that uses photos from your iPhone Camera (pulled directly over USB DCIM or from a watched/local folder) to objectively calibrate OLED text clarity, chromatic subpixel fringing, halo/ringing freedom, and monitor DDC/CI sharpness.

---

## Why USB + Native iPhone Camera (Zero TLS Prompts)

Opening a browser camera viewfinder on an iPhone against a local PC IP requires trusting self-signed HTTPS certificates (`"This Connection Is Not Private"`). **OledLens eliminates any local web server or TLS certificate completely:**

1. Plug your iPhone into your Windows 11 PC over USB, unlock it, and tap **Trust This Computer** if prompted.
2. Open the built-in **iPhone Camera** app (1× Main or 0.5× Macro lens) and shoot the 1:1 DirectWrite optical target with 4 corner alignment markers (`Green TL`, `Cyan TR`, `Magenta BL`, `Yellow BR`).
3. OledLens detects your unlocked iPhone via Windows Portable Devices (`This PC\Apple iPhone\Internal Storage\DCIM`), automatically pulls newly snapped full-resolution photos (preserving full EXIF shutter speed, ISO, focal length, and lens identity), scores each Windows + DDC/CI configuration, and recommends the highest human-eye readability preset.

No local network listeners, no firewall prompts, no browser TLS warnings, and zero cloud uploads.

---

## Download & Install (Windows 11 x64)

1. Go to the [Releases](https://github.com/kabronkline/oledlens/releases) page.
2. Download either:
   - **`OledLens-Setup-<version>-win-x64.exe`** — Standard Windows installer (user-level, no admin required, Start Menu + Desktop shortcuts + Uninstaller).
   - **`OledLens-Portable-<version>-win-x64.exe`** — Self-contained standalone executable; run directly with no installation.
3. Verify the Authenticode signature (see [SECURITY.md](SECURITY.md)):
   ```powershell
   Get-AuthenticodeSignature .\OledLens-Setup-<version>-win-x64.exe
   ```

---

## Features

- **5-Step Guided iPhone Calibration Wizard**: Connect USB iPhone → Prepare Target (`F11` Fullscreen Blackout available) → Shoot & Auto-Pull (`Framed`, `Focus`, `Shutter`, `Exposure` photo checks) → Ranked Comparison Leaderboard → Safe One-Click Apply & Restore.
- **Per-Monitor DirectWrite & Global GDI Control**: Tunes `Avalon.Graphics\<DISPLAY#>` (`GammaLevel`, `PixelStructure`, `ClearTypeLevel`, `EnhancedContrastLevel`, `GrayscaleEnhancedContrastLevel`, `TextContrastLevel`) and global ClearType/Standard smoothing (`SystemParametersInfo`), with full `HKLM` fallback awareness and true restore-by-deletion.
- **EDID OLED & Signal Path Inspection**: Reads physical raw DPI/PPD, RGB vs. YCbCr chroma subsampling, HDR SDR-white-level, CTA-861 OLED metadata signatures, and supports 2026 RGB-Stripe WOLED / QD-OLED V-Stripe layouts.
- **Real OS Rendering Inspector (`--inspect`)**: Inspects real OS typography across native WPF, DirectWrite, multi-font Win32 GDI (`Segoe UI`, `Tahoma`, `Verdana`, `Arial`, `Consolas`), and Chromium/Skia via WebView2.
- **Automatic First-Launch Snapshot & Manual Backups**: Captures original Windows settings before touching any key and migrates any legacy `%LocalAppData%\WinOledType\backups` snapshots automatically to `%LocalAppData%\OledLens\backups`.

---

## Building From Source

Prerequisites: **.NET 10 SDK** (`net10.0-windows`) on Windows 10/11.

```powershell
dotnet build OledLens.sln -c Release
dotnet test OledLens.sln -c Release --no-build
dotnet publish src\OledLens\OledLens.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```
