# OledLens

**OledLens** is a native Windows 11 WPF + DirectWrite utility that turns your iPhone into an optical calibration instrument to optimize OLED text clarity, chromatic subpixel fringing, halo/ringing freedom, and monitor DDC/CI sharpness.

---

## Live Alignment Grid Architecture (Ephemeral Cloudflare HTTPS Tunnel)

To run the live in-app Safari Camera HUD (`getUserMedia` + real-time `<canvas>` corner alignment overlay + 5 live green/red indicators for **Frame**, **Distance**, **Level**, **Focus**, **Steady**) **with zero TLS certificate prompts and zero CA/profile installs**, OledLens uses an ephemeral **Cloudflare Quick Tunnel**:

1. **Zero-Config Publicly Trusted HTTPS**: On startup, OledLens launches a pinned official `cloudflared` (`2026.12.0`, SHA-256 verified) subprocess pointed at a **loopback-only** (`127.0.0.1`) Kestrel origin, producing a temporary `https://<random>.trycloudflare.com` endpoint trusted natively by iOS Safari.
2. **Per-Session 256-Bit Token Pairing**: Each QR code embeds `?t=<256-bit random token>`. Unauthorized requests receive `403 Forbidden`; valid QR opens establish an `HttpOnly; Strict` session cookie plus header verification (`X-OledLens-Token`).
3. **Ephemeral Lifetime**: Closing OledLens shuts down both `cloudflared` (enforced by a Windows Job Object kill-on-close handle) and the loopback origin, destroying the temporary tunnel immediately.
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

- **5-Step Guided iPhone Calibration Wizard**: Connect via HTTPS QR → Line Up (`F11` Fullscreen Blackout available) → Live Viewfinder Auto-Sweep (`Frame`, `Distance`, `Level`, `Focus`, `Steady`) → Ranked Side-by-Side Results → Apply Winning Config.
- **Per-Monitor DirectWrite & Global GDI Control**: Tunes `Avalon.Graphics\<DISPLAY#>` and global ClearType/Standard smoothing (`SystemParametersInfo`) with `HKLM` fallback detection and true restore-by-deletion.
- **EDID OLED & Signal Path Inspection**: Detects raw DPI/PPD, RGB vs. YCbCr chroma subsampling, HDR SDR-white-level, CTA-861 OLED metadata signatures, and 2026 RGB-Stripe WOLED / QD-OLED V-Stripe layouts.
- **Real OS Rendering Inspector (`--inspect`)**: Side-by-side WPF, DirectWrite, multi-font Win32 GDI, and Chromium/Skia (WebView2) verification.

---

## Building From Source

Prerequisites: **.NET 10 SDK** (`net10.0-windows`) on Windows 10/11.

```powershell
dotnet build OledLens.sln -c Release
dotnet test OledLens.sln -c Release --no-build
dotnet publish src\OledLens\OledLens.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish
```
