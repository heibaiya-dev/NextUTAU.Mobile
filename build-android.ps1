param(
    [ValidateSet('arm64','x64')][string]$Arch = 'arm64',
    [string]$Sdk = $env:ANDROID_HOME,
    [string]$Jdk = $env:JAVA_HOME,
    [string]$Ndk = $env:ANDROID_NDK_HOME,
    [string]$DotNet = 'dotnet',
    [switch]$ReuseNative,
    [switch]$NoRestore
)

# 在全新工程中直接编译 NDK；默认不使用发布私钥，生成可安装的本地签名测试版。
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $env:AVALONIA_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    if (!$Sdk) { $Sdk = $env:ANDROID_SDK_ROOT }
    if (!$Sdk -and $env:LOCALAPPDATA) { $Sdk = Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
    if (!$Sdk -or !$Jdk) { throw 'Set ANDROID_HOME / JAVA_HOME or pass -Sdk and -Jdk.' }
    $Sdk = (Resolve-Path $Sdk).Path
    $Jdk = (Resolve-Path $Jdk).Path
    $env:JAVA_HOME = $Jdk
    $env:ANDROID_HOME = $Sdk
    if (!$Ndk) { $Ndk = Join-Path $Sdk 'ndk/30.0.16248370' }
    $rid = "android-$Arch"
    if (!$ReuseNative) {
        python native/build_android.py --rid $rid --ndk $Ndk
        if ($LASTEXITCODE) { throw 'Android native build failed.' }
    }
    $hostProject = 'OpenUtauMobile.Android/OpenUtauMobile.Android.csproj'
    $outDir = Join-Path $PSScriptRoot "artifacts/apk/$rid"
    $options = @('publish', $hostProject, '-c', 'Release', '-r', $rid, '-o', $outDir,
        "-p:AndroidSdkDirectory=$Sdk", "-p:JavaSdkDirectory=$Jdk", '-p:NextUseLocalNative=true',
        '-p:AndroidPackageFormats=apk', '-p:AndroidCreatePackagePerAbi=false', '-p:UseMonoRuntime=true',
        '-p:PublishTrimmed=false', '-p:RunAOTCompilation=false', '-p:AndroidUseAssemblyStore=true',
        '-p:DebugType=none', '-p:DebugSymbols=false', '-v:minimal')
    if ($NoRestore) { $options += '--no-restore' }
    & $DotNet @options
    if ($LASTEXITCODE) { throw 'Android publish failed.' }
    $apk = Join-Path $outDir 'org.nextutau.mobile-Signed.apk'
    if (!(Test-Path -LiteralPath $apk -PathType Leaf)) { throw "Signed APK missing: $apk" }
    $output = New-Item -ItemType Directory -Force -Path (Join-Path $PSScriptRoot 'output')
    $name = "NextUTAU-Mobile-$rid.apk"
    $path = Join-Path $output.FullName $name
    Copy-Item -LiteralPath $apk -Destination $path -Force
    $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath "$path.sha256" -Value "$hash  $name" -Encoding Ascii
    Write-Host "$path  SHA-256: $hash"
} finally {
    Pop-Location
}
