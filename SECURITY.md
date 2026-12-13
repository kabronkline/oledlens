# Security & Release Verification

## Offline & Privacy Guarantees

- **Zero Network Servers**: OledLens runs 100% locally on your Windows 11 PC. It opens no listening TCP/HTTP/HTTPS ports and requires no firewall exceptions.
- **Direct USB WPD / File Import Only**: iPhone photos are read directly from `This PC\Apple iPhone\Internal Storage\DCIM` via Windows Shell WPD or from a user-selected local folder—nothing is ever uploaded to any server.
- **Reversible Registry & DDC/CI Snapshots**: On first launch, OledLens saves your original per-display DirectWrite settings and global GDI smoothing state under `%LocalAppData%\OledLens\backups\original-snapshot.json` and supports true restore-by-deletion for clean defaults.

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
