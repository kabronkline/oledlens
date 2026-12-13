# Security & Release Verification

## Local HTTPS CA Security Architecture

When calibrating with the live iPhone Camera HUD over local Wi-Fi or USB IP, OledLens creates a per-machine Local Root CA engineered to prevent key theft or certificate misuse:

- **Non-Exportable Windows CNG Keys (`CngExportPolicies.None`)**: Generated inside Microsoft Software Key Storage Provider (DPAPI user-scoped). Private keys never touch disk as `.pfx` / `.pem` and raise `CryptographicException` on export attempts.
- **Critical X.509 Name Constraints (`OID 2.5.29.30`, `critical: true`)**: Cryptographically permits **only** `localhost`, `.local`, and private IPv4 subnets (`127.0.0.0/8`, `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `169.254.0.0/16`) with `PathLengthConstraint = 0` and `ServerAuth` EKU only.
- **Short-Lived Leaf Certificates (7 days)**: Public IPs discovered on any interface are explicitly stripped before leaf signing.
- **Full Cleanup Inside Wizard & Uninstaller**: Step 5 of the Guided Wizard, the optional **Auto-remove on exit** toggle, and the NSIS Uninstaller (`--uninstall-ca`) remove the CA from `StoreName.Root` and permanently delete both CNG keys.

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
