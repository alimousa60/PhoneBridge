<#
.SYNOPSIS
  PhoneBridge — إنشاء/تجديد شهادة TLS ذاتية للخادم (LAN).
.DESCRIPTION
  يُنشئ pfx صالحاً لـ Kestrel (TLS 1.3) ويطبع بصمة SHA-256 التي تظهر في QR.
  يستخدم PowerShell New-SelfSignedCertificate (مدمج في Windows) — بدون أي أداة خارجية.
.EXAMPLE
  .\scripts\gen-cert.ps1
  .\scripts\gen-cert.ps1 -Days 365 -Force
#>
[CmdletBinding()]
param(
    [int]$Days = 365,
    [string]$Subject = 'CN=PhoneBridge',
    [string]$OutDir = (Join-Path $PSScriptRoot '..\server\SignalServer\certs'),
    [string]$Password = 'PhoneBridge-dev-cert',
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Force -Path $OutDir | Out-Null }
$OutDir = (Resolve-Path $OutDir).Path
$pfxPath = Join-Path $OutDir 'server.pfx'

if ((Test-Path $pfxPath) -and -not $Force) {
    Write-Host "[i] الشهادة موجودة مسبقاً: $pfxPath (استخدم -Force للتجديد)" -ForegroundColor Yellow
} else {
    $cert = New-SelfSignedCertificate `
        -Subject $Subject `
        -CertStoreLocation 'Cert:\CurrentUser\My' `
        -KeyExportPolicy Exportable `
        -KeySpec Signature `
        -KeyLength 2048 `
        -HashAlgorithm sha256 `
        -NotAfter (Get-Date).AddDays($Days) `
        -DnsName 'localhost', 'phonebridge.local' `
        -KeyUsage DigitalSignature, KeyEncipherment `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.1')

    $securePwd = ConvertTo-SecureString -String $Password -Force -AsPlainText
    Export-PfxCertificate -Cert $cert -FilePath $pfxPath -Password $securePwd | Out-Null

    # إزالة النسخة من المستودع لتجنب التسرّب
    Remove-Item -Path "Cert:\CurrentUser\My\$($cert.Thumbprint)" -ErrorAction SilentlyContinue
    Write-Host "[✓] أُنشئت الشهادة: $pfxPath" -ForegroundColor Green
    Write-Host "    كلمة مرور PFX: $Password  (غيّرها في الإنتاج عبر appsettings)" -ForegroundColor Yellow
}

# طباعة البصمة (SHA-256) — نفس ما يُقارن في QR/Pinning
$certBytes = [System.IO.File]::ReadAllBytes($pfxPath)
$sha = [System.Security.Cryptography.SHA256]::Create()
$hash = ($sha.ComputeHash($certBytes) | ForEach-Object { $_.ToString('X2') }) -join ':'
Write-Host "[TLS] بصمة SHA-256 لملف pfx: $hash" -ForegroundColor Cyan
Write-Host "     (البصمة الفعلية للشهادة تُطبع عند تشغيل الخادم وتدخل في QR تلقائياً)"
