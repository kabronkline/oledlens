# Security & Release Verification

## Plain-HTTP Companion Design (No Certificate Installation)

OledLens communicates with your iPhone strictly over plain local HTTP (`http://<lan-or-usb-ip>:8088/`) or direct USB WPD transfer (`Internal Storage\YYYYMM_*` / `DCIM`):

- **Zero Certificate Trust Changes**: OledLens never generates, installs, or modifies root CAs or TLS trust stores on either Windows or iOS.
- **Local Capture Storage**: Uploaded calibration photos and focus-sweep videos are stored locally under `%LocalAppData%\OledLens\captures` and analyzed entirely offline on your PC.
- **No Unsolicited Registry Changes**: Calibration sweeps restore your pre-session DirectWrite, GDI, and monitor DDC/CI settings if cancelled or when switching back.

## Release Authenticity & Code Signing

Official release installers (`OledLens-Setup-*-win-x64.exe`) and portable binaries (`OledLens-Portable-*-win-x64.exe`) published on GitHub Releases are:

1. **Authenticode Signed** via **Microsoft Azure Trusted Signing** (`Kabron Kline`) with an RFC 3161 SHA-256 timestamp (`http://timestamp.acs.microsoft.com`).
2. Accompanied by **`SHA256SUMS.txt`** and **GitHub SLSA Build Provenance Attestations**.

To verify a downloaded binary locally in Windows PowerShell:

```powershell
Get-AuthenticodeSignature .\OledLens-Setup-<version>-win-x64.exe |
  Format-List Status, StatusMessage, @{Name='Signer';Expression={$_.SignerCertificate.Subject}}, @{Name='Timestamp';Expression={$_.TimeStamperCertificate.Subject}}

Get-FileHash .\OledLens-Setup-<version>-win-x64.exe -Algorithm SHA256
```

## Reporting Vulnerabilities

Please report security issues privately via GitHub Security Advisories on `kabronkline/oledlens` rather than opening a public issue.
