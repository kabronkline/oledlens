# Security & Release Verification

## Ephemeral Cloudflare HTTPS Tunnel Security Architecture

To give iPhone Safari a real, browser-trusted HTTPS `Secure Context` for live camera alignment **without installing any Root CAs or profiles on Windows or iOS**, OledLens isolates and authenticates the tunnel strictly:

- **Pinned Binary + SHA-256 Verification**: OledLens downloads the official `cloudflared` release (`2026.12.0`) into `%LocalAppData%\OledLens\tools\` and verifies its exact SHA-256 digest (`d0e5ea55d46d0d28e5b55029f5a960b08751594634eb75e43652aeeb0082bcba`) before launching it. Mismatched downloads are aborted and deleted.
- **Loopback-Only Origin**: Kestrel listens strictly on `127.0.0.1` (not LAN `0.0.0.0`), so no un-tunneled LAN device can reach it directly.
- **256-Bit Per-Session Pairing Token**: Every session generates a fresh 32-byte cryptographically random token (`RandomNumberGenerator.GetBytes(32)`) checked via constant-time comparison (`CryptographicOperations.FixedTimeEquals`) from the QR URL query (`?t=...`), `HttpOnly; SameSite=Strict; Secure` cookie, and `X-OledLens-Token` header. Random tunnel probes receive `403 Forbidden`.
- **Automatic Child Process Cleanup**: `cloudflared` is attached to a Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), tearing down the tunnel immediately when OledLens exits or terminates.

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
