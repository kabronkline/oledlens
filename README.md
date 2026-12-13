# OledLens

**OledLens** is a native Windows 11 WPF + DirectWrite utility that turns your iPhone into an optical calibration instrument to optimize OLED text clarity, chromatic subpixel fringing, halo/ringing freedom, and monitor DDC/CI sharpness.

---

## Trusted Local HTTPS Architecture (Non-Exportable Windows CNG CA)

OledLens streams a guided fullscreen Camera HUD (`1×`, `0.5× Macro`, `Telephoto`) directly from a local Kestrel HTTPS server with **5 live green/red alignment indicators** (`Frame`, `Distance`, `Level`, `Focus`, `Steady`) and automated config sweeps — without leaving an insecure or abuse-prone certificate behind:

1. **Windows CNG Hardware-Hardened Private Key**: Both the Local CA and short-lived (7-day) leaf TLS keys are generated in `MicrosoftSoftwareKeyStorageProvider` with **`CngExportPolicies.None`** (DPAPI user-scoped, non-exportable — the private key cannot be extracted as a `.pfx` or copied off your machine).
2. **Critical X.509 Name Constraints**: The CA is cryptographically constrained by `OID 2.5.29.30 (critical)` strictly to `localhost`, `.local`, and private LAN/USB subnets (`127.0.0.0/8`, `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `169.254.0.0/16`). Any leaf cert for a public domain or IP is rejected by Windows CryptoAPI and Apple `SecTrust`.
3. **Guided Install & Uninstall Lifecycle**:
   - **Installer (`OledLens-Setup`)**: Optional checked component installs the public Local CA into `CurrentUser\Root` (`--install-ca`).
   - **Wizard Step 1 & Step 5**: Install or remove the Local CA + destroy CNG keys in one click, or enable **Auto-remove Local CA whenever OledLens closes**.
   - **Uninstaller**: Prompts with a checked checkbox to remove the CA and destroy its Windows CNG private keys (`--uninstall-ca`).
4. **Zero-Network USB Option**: You can also import photos directly over USB from modern iOS `Internal Storage\YYYYMM_*` folders or `DCIM` with one click.

---

## Download & Install (Windows 11 x64)

1. Go to the [Releases](https://github.com/kabronkline/oledlens/releases) page.
2. Download either:
   - **`OledLens-Setup-<version>-win-x64.exe`** — Standard Windows installer (user-level, Start Menu + Desktop shortcuts, installs & uninstalls Local CA cleanly).
   - **`OledLens-Portable-<version>-win-x64.exe`** — Self-contained standalone executable; run directly with no installation.
3. Verify the Authenticode signature (see [SECURITY.md](SECURITY.md)):
   ```powershell
   Get-AuthenticodeSignature .\OledLens-Setup-<version>-win-x64.exe
   ```

---

## Features

- **5-Step Guided iPhone Calibration Wizard**: Connect & Trust Local CA → Line Up (`F11` Fullscreen Blackout available) → Guided Auto-Sweep (`Framed`, `Distance`, `Level`, `Focus`, `Steady`) → Ranked Side-by-Side Results → Apply & Remove Local CA.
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
