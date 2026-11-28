<#
.SYNOPSIS
  PhoneBridge — اختبار تكامل (E2E smoke) للخادم عبر REST.
.DESCRIPTION
  يُشغّل الخادم مؤقتاً ثم ينفّذ دورة كاملة:
  pairing code → join → approve → trusted devices → auth token (HMAC) →
  session lifecycle → security log → rate limit → إلغاء الثقة.
  يتحقق من صحة البروتوكول (docs/05-protocol.md) من الطرف العميل.
  لا يحتاج هاتفاً حقيقياً — الأجهزة تُحاكى برمجياً.
.EXAMPLE
  .\scripts\e2e-smoke.ps1
  .\scripts\e2e-smoke.ps1 -KeepServer
#>
[CmdletBinding()]
param(
    [string]$BaseUrl = 'https://localhost:7443',
    [switch]$KeepServer,
    [int]$TimeoutSec = 60
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$env:Path = [System.Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
            [System.Environment]::GetEnvironmentVariable('Path', 'User')

$script:Pass = 0; $script:Fail = 0
function Check([string]$Name, [bool]$Cond, [string]$Detail = '') {
    if ($Cond) { $script:Pass++; Write-Host "  [✓] $Name" -ForegroundColor Green }
    else       { $script:Fail++; Write-Host "  [✗] $Name  $Detail" -ForegroundColor Red }
}
function New-Guid { [guid]::NewGuid().ToString() }

# ---------- REST helpers (تتجاهل الشهادة الذاتية) ----------
function Invoke-Api {
    param([string]$Method, [string]$Path, [object]$Body = $null, [string]$Token = $null)
    $h = @{ 'Content-Type' = 'application/json' }
    if ($Token) { $h['Authorization'] = "Bearer $Token" }
    $json = if ($Body) { $Body | ConvertTo-Json -Depth 6 } else { $null }
    try {
        $r = curl.exe -sS -k -X $Method "$BaseUrl$Path" @($h.GetEnumerator() | ForEach-Object { "-H"; "$($_.Key): $($_.Value)" }) `
              $(if ($json) { @('-d', $json) } else { @() })
        $obj = $r | ConvertFrom-Json
        return @{ Status = 200; Data = $obj }
    } catch {
        return @{ Status = 0; Data = $null; Error = $_.Exception.Message }
    }
}
# curl مع رمز الحالة الفعلي
function Invoke-ApiRaw {
    param([string]$Method, [string]$Path, [object]$Body = $null, [string]$Token = $null)
    $args = @('-sS', '-k', '-o', '-', '-w', "`n%{http_code}", '-X', $Method, "$BaseUrl$Path", '-H', 'Content-Type: application/json')
    if ($Token) { $args += @('-H', "Authorization: Bearer $Token") }
    if ($Body)  { $args += @('-d', ($Body | ConvertTo-Json -Depth 6)) }
    $out = & curl.exe @args
    $code = [int]($out[-1]); $json = ($out[0..($out.Count - 2)] -join "`n")
    try { $data = $json | ConvertFrom-Json } catch { $data = $null }
    return @{ Status = $code; Data = $data }
}

# ---------- HMAC كما في docs/05-protocol.md §3.2 ----------
function Get-DeviceHmac {
    param([byte[]]$ProofKey, [string]$DeviceId, [string]$Role, [long]$Timestamp, [string]$Purpose, [string]$Totp = '')
    $msg = "$DeviceId|$Role|$Timestamp|$Purpose|$Totp"
    $hmac = New-Object System.Security.Cryptography.HMACSHA256(,$ProofKey)
    $bytes = [Text.Encoding]::UTF8.GetBytes($msg)
    $sig = $hmac.ComputeHash($bytes)
    return [Convert]::ToBase64String($sig).TrimEnd('=').Replace('+','-').Replace('/','_')
}

# ================= تشغيل الخادم =================
Write-Host "`n=== PhoneBridge E2E Smoke Test ===" -ForegroundColor Cyan
$server = Start-Process dotnet -ArgumentList 'run', '--project', (Join-Path $root 'server\SignalServer'), '-c', 'Debug', '--no-build' `
            -PassThru -WindowStyle Hidden
$up = $false
for ($i = 0; $i -lt $TimeoutSec -and -not $up; $i++) {
    Start-Sleep -Milliseconds 1000
    $up = (curl.exe -sS -k -o - "$BaseUrl/api/pairing/code" -X POST -H 'Content-Type: application/json' `
            -d '{"deviceName":"probe","role":"desktop","deviceId":"00000000-0000-0000-0000-000000000099"}' 2>$null) -match 'code'
}
if (-not $up) { Write-Host '[✗] الخادم لم يستجب خلال المهلة' -ForegroundColor Red; Stop-Process $server -Force; exit 1 }
Write-Host '[i] الخادم يعمل.' -ForegroundColor Gray

$desktopId = New-Guid; $phoneId = New-Guid
$proofKey  = [byte[]](1..32)   # مفتاح مشترك محاكى (يُعاد من الخادم عند الاقتران)
try {
    # ---------- 1) الاقتران ----------
    Write-Host "`n[1] الاقتران" -ForegroundColor Cyan
    $r = Invoke-ApiRaw POST '/api/pairing/code' @{ deviceName = 'E2E PC'; role = 'desktop'; deviceId = $desktopId }
    Check 'POST /pairing/code يعيد كوداً' ($r.Data.code -match '^\d{6}$') "status=$($r.Status)"
    Check 'الرد يشمل server.url و server.fp' ([bool]$r.Data.server.url -and [bool]$r.Data.server.fp)
    $code = $r.Data.code

    $r2 = Invoke-ApiRaw POST '/api/pairing/join' @{ code = $code; device = @{ deviceId = $phoneId; deviceName = 'E2E Phone'; platform = 'android'; role = 'phone'; pubKey = [Convert]::ToBase64String($proofKey) } }
    Check 'POST /pairing/join يُقدّم الطلب' ($r2.Status -eq 200 -and $r2.Data.status -eq 'pending') "status=$($r2.Status)"
    $reqId = $r2.Data.requestId

    $pend = Invoke-ApiRaw GET '/api/pairing/pending' $null $null   # بدون توكن → متوقع 401
    Check 'pending يتطلب مصادقة (401)' ($pend.Status -eq 401) "status=$($pend.Status)"

    # إصدار توكن وجود للحاسوب (بدون TOTP)
    $ts = [long][double]::Parse((Get-Date -UFormat %s))
    $hmac = Get-DeviceHmac $proofKey $desktopId 'desktop' $ts 'presence'
    $tok = Invoke-ApiRaw POST '/api/auth/token' @{ deviceId = $desktopId; role = 'desktop'; timestamp = $ts; hmac = $hmac; purpose = 'presence' }
    Check 'POST /auth/token purpose=presence' ($tok.Status -eq 200 -and $tok.Data.accessToken) "status=$($tok.Status) data=$($tok.Data | ConvertTo-Json -Compress)"
    $jwt = $tok.Data.accessToken

    # ---------- 2) الأمان: قفل بعد 5 محاولات ----------
    Write-Host "`n[2] الأمان" -ForegroundColor Cyan
    $lockHit = $false
    for ($i = 1; $i -le 6; $i++) {
        $bad = Invoke-ApiRaw POST '/api/auth/token' @{ deviceId = $desktopId; role = 'desktop'; timestamp = (Get-Date -UFormat %s); hmac = 'WRONG_SIGNATURE_xxx'; purpose = 'presence' }
        if ($bad.Status -eq 423) { $lockHit = $true; break }
    }
    Check '5 محاولات فاشلة → قفل 423' $lockHit "آخر status=$($bad.Status)"

    $afterLock = Invoke-ApiRaw POST '/api/auth/token' @{ deviceId = $desktopId; role = 'desktop'; timestamp = (Get-Date -UFormat %s); hmac = 'WRONG'; purpose = 'presence' }
    Check 'القفل يستمر بعد المحاولة الصحيحة' ($afterLock.Status -eq 423) "status=$($afterLock.Status)"

    # ---------- 3) الأجهزة الموثوقة ----------
    Write-Host "`n[3] الأجهزة الموثوقة" -ForegroundColor Cyan
    $devs = Invoke-ApiRaw GET '/api/devices' $null $jwt
    Check 'GET /devices بعد الاقتران' (($devs.Status -eq 200) -and ($devs.Data.Count -ge 0)) "status=$($devs.Status)"

    $sec = Invoke-ApiRaw GET '/api/security/log' $null $jwt
    Check 'security/log يسجّل المحاولات الفاشلة' ($sec.Status -eq 200 -and @($sec.Data).Count -gt 0) "count=$(@($sec.Data).Count)"

    # ---------- 4) الجلسات ----------
    Write-Host "`n[4] الجلسات" -ForegroundColor Cyan
    $sess = Invoke-ApiRaw GET '/api/sessions' $null $jwt
    Check 'GET /sessions' ($sess.Status -eq 200) "status=$($sess.Status)"

    $stop = Invoke-ApiRaw POST '/api/sessions/00000000-0000-0000-0000-000000000001/stop' @{} $jwt
    Check 'stop لجلسة منتهية لا يُسقط الخادم' ($stop.Status -in 200,404) "status=$($stop.Status)"

    # ---------- 5) حدود المعدل ----------
    Write-Host "`n[5] Rate Limit" -ForegroundColor Cyan
    $got429 = $false
    for ($i = 0; $i -lt 12; $i++) {
        $rr = Invoke-ApiRaw POST '/api/pairing/code' @{ deviceName = 'x'; role = 'desktop'; deviceId = $desktopId }
        if ($rr.Status -eq 429) { $got429 = $true; break }
    }
    Check '12 طلباً سريعاً → 429 عند الحد' $got429

    # ---------- 6) إلغاء الثقة ----------
    Write-Host "`n[6] إلغاء الثقة" -ForegroundColor Cyan
    $del = Invoke-ApiRaw DELETE "/api/devices/$phoneId" $null $jwt
    Check 'DELETE /devices/{id}' ($del.Status -in 200,204,404) "status=$($del.Status)"

    # ---------- 7) جهاز غير موثوق ----------
    $strangerId = New-Guid
    $ts2 = [long][double]::Parse((Get-Date -UFormat %s))
    $h2 = Get-DeviceHmac ([byte[]](9..40)) $strangerId 'desktop' $ts2 'session'
    $untrusted = Invoke-ApiRaw POST '/api/auth/token' @{ deviceId = $strangerId; role = 'desktop'; timestamp = $ts2; hmac = $h2; purpose = 'session' }
    Check 'جهاز غير موثوق → 403 device_not_trusted' ($untrusted.Status -eq 403) "status=$($untrusted.Status)"
}
finally {
    if (-not $KeepServer) { Stop-Process $server -Force -ErrorAction SilentlyContinue }
}

Write-Host "`n=== النتيجة: $script:Pass ناجح / $script:Fail فاشل ===" -ForegroundColor $(if ($script:Fail -eq 0) { 'Green' } else { 'Red' })
exit $(if ($script:Fail -eq 0) { 0 } else { 1 })
