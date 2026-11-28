<#
.SYNOPSIS
  PhoneBridge — بناء نسخة Android للإصدار (APK موقّع).
.DESCRIPTION
  يبني app-release.apk (يستخدم keystore محلي يُنشأ تلقائياً إن لم يوجد) وينسخه
  إلى dist/ مع بيانات الإصدار. للتجربة الداخلية فقط — للنشر على المتجر يلزم توقيع رسمي.
.EXAMPLE
  .\scripts\package-android.ps1
#>
[CmdletBinding()]
param(
    [string]$KeystorePassword = 'phonebridge-local'
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$androidDir = Join-Path $root 'android'
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null

# تحديث JAVA_HOME إن لزم
if (-not $env:JAVA_HOME) {
    $jdk = Get-ChildItem 'C:\Program Files\Microsoft\jdk-*-hotspot' -Directory -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($jdk) { $env:JAVA_HOME = $jdk.FullName }
}
if (-not $env:ANDROID_HOME) {
    $sdk = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
    if (Test-Path $sdk) { $env:ANDROID_HOME = $sdk }
}

# إنشاء keystore محلي (تطوير) إن لم يوجد
$ks = Join-Path $androidDir 'phonebridge-release.jks'
if (-not (Test-Path $ks)) {
    Write-Host '[i] إنشاء keystore محلي للتطوير…' -ForegroundColor Yellow
    & keytool -genkeypair -v -keystore $ks -alias phonebridge `
        -keyalg RSA -keysize 2048 -validity 10000 `
        -storepass $KeystorePassword -keypass $KeystorePassword `
        -dname 'CN=PhoneBridge Dev, O=PhoneBridge, C=SA'
}

Write-Host '[1/2] بناء app-release.apk…' -ForegroundColor Cyan
Push-Location $androidDir
try {
    & .\gradlew.bat assembleRelease
    if ($LASTEXITCODE -ne 0) { throw 'فشل بناء Android' }
}
finally { Pop-Location }

$apk = Join-Path $androidDir 'app\build\outputs\apk\release\app-release.apk'
if (-not (Test-Path $apk)) { throw "لم يُنشأ APK: $apk" }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$dest = Join-Path $dist "PhoneBridge-$stamp.apk"
Copy-Item $apk $dest -Force

Write-Host "[✓] النسخة جاهزة: $dest" -ForegroundColor Green
Write-Host '    للتجربة: adb install -r <path>' -ForegroundColor Gray
