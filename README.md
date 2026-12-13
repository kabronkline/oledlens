# OledLens

**OledLens** is a native Windows 11 WPF + DirectWrite utility that turns your iPhone into an optical calibration instrument to optimize OLED text clarity, chromatic subpixel fringing, halo/ringing freedom, and monitor DDC/CI sharpness.

---

## Plain-HTTP Native Camera Companion (Zero Certificates / Zero Prompts)

OledLens runs a lightweight local **plain-HTTP** companion server (`http://<lan-or-usb-ip>:8088/`) alongside direct USB WPD DCIM import so there are **no TLS certificates, no Local CAs, and zero browser certificate prompts** on either iPhone or Windows:

1. **QR Pairing in Safari**: Scan the Step 1 QR code with your iPhone Camera app to open the OledLens mobile page cleanly in Safari.
2. **Native iPhone Camera Picker (`capture="environment"`)**: Tapping **Take Photo of Target** opens your iPhone's native camera (`0.5× Macro`, `1× Main`, `Telephoto`) at full resolution with EXIF metadata preserved and uploads directly over local HTTP (`POST /api/upload`).
3. **Live Quality Checks & Auto-Advance**: Each photo is checked immediately for **Framed** (4 colored corner markers locked), **Focus**, **Shutter** (OLED PWM/refresh banding), and **Exposure**, returning instant Green/Red pills to both your iPhone and PC. When locked, the PC automatically steps to the next OS + DDC/CI candidate.
4. **Zero-Network USB Option**: You can also import photos directly over USB from modern iOS `Internal Storage\YYYYMM_*` folders or `DCIM` with one click.

---

## Download & Install (Windows 11 x64)

1. Go to the [Releases](https://github.com/kabronkline/oledlens/releases) page.
2. Download either:
   - **`OledLens-Setup-<version>-win-x64.exe`** — Standard Windows installer (user-level, Start Menu + Desktop shortcuts).
   - **`OledLens-Portable-<version>-win-x64.exe`** — Self-contained standalone executable; run directly with no installation.
3. Verify the Authenticode signature (see [SECURITY.md](SECURITY.md)):
   ```powershell
   Get-AuthenticodeSignature .\OledLens-Setup-<version>-win-x64.exe
   ```

---

## Features

- **5-Step Guided iPhone Calibration Wizard**: Connect via HTTP QR → Prepare Target (`F11` Fullscreen Blackout available) → Guided Auto-Advance Capture (`Framed`, `Focus`, `Shutter`, `Exposure`) → Ranked Side-by-Side Results → Apply Winning Config.
- **Per-Monitor DirectWrite & Global GDI Control**: Tunes `Avalon.Graphics\<DISPLAY#>` and global ClearType/Standard smoothing (`SystemParametersInfo`) with `HKLM` fallback detection and true restore-by-deletion.
- **EDID OLED & Signal Path Inspection**: Detects raw DPI/PPD, RGB vs. YCbCr chroma subsampling, HDR SDR-white-level, CTA-861 OLED metadata signatures, and 2026 RGB-Stripe WOLED / QD-OLED V-Stripe layouts.
- **Real OS Rendering Inspector (`--inspect`)**: Opt-in side-by-side WPF, DirectWrite, multi-font Win32 GDI, and Chromium/Skia (WebView2) verification.

---

## Building From Source

Prerequisites: **.NET 10 SDK** (`net10.0-windows`) on Windows 10/11.

```powershell
dotnet build OledLens.sln -c Release
dotnet test OledLens.sln -c Release --no-build
dotnet publish src\OledLens\OledLens.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```
