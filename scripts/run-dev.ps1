<#
.SYNOPSIS
  PhoneBridge — تشغيل بيئة التطوير المحلية (خادم + سطح المكتب) معاً.
.DESCRIPTION
  يبني ثم يشغّل SignalServer على المنفذ 7443 وينتظر حتى يجهز،
  ثم يشغّل تطبيق WPF. اضغط Ctrl+C لإيقاف الجميع.
.EXAMPLE
  .\scripts\run-dev.ps1
  .\scripts\run-dev.ps1 -SkipBuild -ServerOnly
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$ServerOnly,
    [switch]$DesktopOnly
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')

# تحديث PATH لرؤية dotnet إن تثبَّت حديثاً
$env:Path = [System.Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
            [System.Environment]::GetEnvironmentVariable('Path', 'User')

if (-not $SkipBuild) {
    Write-Host '[1/3] البناء…' -ForegroundColor Cyan
    dotnet build (Join-Path $root 'PhoneBridge.sln') -c Debug
    if ($LASTEXITCODE -ne 0) { throw 'فشل البناء' }
}

$procs = @()
try {
    if (-not $DesktopOnly) {
        Write-Host '[2/3] تشغيل الخادم (https://<LAN-IP>:7443)…' -ForegroundColor Cyan
        $procs += Start-Process dotnet -ArgumentList 'run', '--project',
            (Join-Path $root 'server\SignalServer'), '-c', 'Debug' -PassThru
        Start-Sleep -Seconds 4
        Write-Host '      → راجع السجل للحصول على رابط LAN وبصمة الشهادة.' -ForegroundColor Gray
    }

    if (-not $ServerOnly) {
        Write-Host '[3/3] تشغيل تطبيق Windows…' -ForegroundColor Cyan
        $procs += Start-Process dotnet -ArgumentList 'run', '--project',
            (Join-Path $root 'desktop\PhoneBridge.Desktop'), '-c', 'Debug' -PassThru
    }

    Write-Host "`n[✓] يعمل — Ctrl+C للإيقاف." -ForegroundColor Green
    $procs | Wait-Process
}
finally {
    $procs | Where-Object { -not $_.HasExited } | ForEach-Object {
        Write-Host "[i] إيقاف PID $($_.Id)…" -ForegroundColor Yellow
        $_ | Stop-Process -Force -ErrorAction SilentlyContinue
    }
}
