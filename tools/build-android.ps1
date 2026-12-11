# Сборка APK для Android. Запуск из корня репозитория:
#   powershell -ExecutionPolicy Bypass -File tools/build-android.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$ver = '1.9.0'

# Тулчейн: старые пути тулчейна, стандартные установки или пользовательский SDK
$jdkOk = $false
if ($env:JAVA_HOME -and (Test-Path $env:JAVA_HOME)) {
    $jdkOk = Test-Path (Join-Path $env:JAVA_HOME 'bin\java.exe')
}
if (-not $jdkOk) {
    $jdkCandidates = @(
        'D:\android-tools\jdk-17',
        'C:\Program Files\Microsoft\jdk-17.0.21.103-hotspot'
    ) + @(Get-ChildItem 'C:\Program Files\Microsoft' -Directory -Filter 'jdk-17*' -ErrorAction SilentlyContinue |
        ForEach-Object { $_.FullName })
    $env:JAVA_HOME = $jdkCandidates |
        Where-Object { (Test-Path $_) -and (Test-Path (Join-Path $_ 'bin\java.exe')) } |
        Select-Object -First 1
}
if (-not $env:JAVA_HOME) { throw "JDK 17 не найден. Укажите JAVA_HOME." }

$sdkOk = $false
if ($env:ANDROID_SDK_ROOT -and (Test-Path $env:ANDROID_SDK_ROOT)) {
    $sdkOk = Test-Path (Join-Path $env:ANDROID_SDK_ROOT 'platform-tools')
}
if (-not $sdkOk) {
    $sdkCandidates = @(
        'D:\Android\Sdk',
        (Join-Path $env:LOCALAPPDATA 'Android\Sdk')
    )
    $env:ANDROID_SDK_ROOT = $sdkCandidates |
        Where-Object { (Test-Path $_) -and (Test-Path (Join-Path $_ 'platform-tools')) } |
        Select-Object -First 1
}
if (-not $env:ANDROID_SDK_ROOT) { throw "Android SDK не найден. Укажите ANDROID_SDK_ROOT." }
$env:ANDROID_HOME = $env:ANDROID_SDK_ROOT

if (-not $env:NUGET_PACKAGES -and (Test-Path 'D:\nuget-packages')) {
    $env:NUGET_PACKAGES = 'D:\nuget-packages'
}

Write-Host "JAVA_HOME=$env:JAVA_HOME"
Write-Host "ANDROID_SDK_ROOT=$env:ANDROID_SDK_ROOT"
Write-Host "Сборка APK (net10.0-android, Debug, автономный)..."
dotnet build (Join-Path $root 'src/PortScanner.Maui/PortScanner.Maui.csproj') -f net10.0-android -c Debug `
    -p:AndroidSdkDirectory="$env:ANDROID_SDK_ROOT" -p:JavaSdkDirectory="$env:JAVA_HOME" | Out-Null

$apk = Join-Path $root 'src/PortScanner.Maui/bin/Debug/net10.0-android/com.scanport.app-Signed.apk'
if (-not (Test-Path $apk)) { throw "APK не найден: $apk" }

Copy-Item $apk (Join-Path $root "release/ScanPort-android-v$ver.apk") -Force
Write-Host "Готово: release/ScanPort-android-v$ver.apk"
