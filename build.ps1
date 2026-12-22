# Builds the portable app into dist\Safelight.
# With -Zip also packs it into dist\Safelight-<version>-win-x64.zip for a release.
param([switch]$Zip)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-Location $PSScriptRoot

# .NET SDK 10: from PATH, or from the per-user folder used by dotnet-install.ps1
$dotnet = @('dotnet', "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe") |
    Where-Object { (Get-Command $_ -ErrorAction SilentlyContinue) -and ((& $_ --list-sdks) -match '^10\.') } |
    Select-Object -First 1
if (-not $dotnet) { throw '.NET SDK 10 not found. Get it from https://dotnet.microsoft.com/download' }

# libmpv is about 100 MB, so it is downloaded instead of being kept in git.
# This is the LGPL build: the regular one is GPL, which does not go together with the license of WinUI.
$dll = 'native\libmpv-2.dll'
if (-not (Test-Path $dll)) {
    $tag = '2026-12-22-af4a2cd749'
    $name = 'mpv-dev-lgpl-x86_64-20261222-git-af4a2cd749.7z'
    $url = "https://github.com/zhongfly/mpv-winbuild/releases/download/$tag/$name"
    $sha256 = '3d9ce512900fa2978c2f928c2fc457ffc6f65ca40ac0fc57b377847386d75771'
    $tmp = 'obj\mpv'
    New-Item -ItemType Directory -Force native, $tmp | Out-Null
    Write-Host "Downloading $name"
    try { Invoke-WebRequest $url -OutFile "$tmp\mpv.7z" -UseBasicParsing }
    catch { throw "Cannot download $url ($_). If this release is gone, put libmpv-2.dll from another mpv-dev-lgpl-x86_64 build into the native folder." }
    if ((Get-FileHash "$tmp\mpv.7z" -Algorithm SHA256).Hash -ne $sha256) { throw 'The checksum of the libmpv archive does not match.' }
    & "$env:SystemRoot\System32\tar.exe" -xf "$tmp\mpv.7z" -C $tmp libmpv-2.dll
    if ($LASTEXITCODE -ne 0) { throw 'Cannot unpack the archive. Unpack it with 7-Zip and put libmpv-2.dll into the native folder.' }
    Move-Item "$tmp\libmpv-2.dll" $dll
}
if ((Get-FileHash $dll -Algorithm SHA256).Hash -ne 'e38319752b698d15a38b8afb89aeb94120e7842afced81c81f7ebbb05d224f1f') {
    Write-Warning "$dll is not the build listed in THIRD-PARTY.txt. Update that file before publishing a release."
}

& $PSScriptRoot\thumbnails\build.ps1

& $dotnet publish Safelight.csproj -c Release -o dist\Safelight
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Write-Host "Done: $PSScriptRoot\dist\Safelight\Safelight.exe"

if ($Zip) {
    $version = ([xml](Get-Content Safelight.csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    $archive = "dist\Safelight-$version-win-x64.zip"
    if (Test-Path $archive) { Remove-Item $archive }
    # Data holds settings and thumbnails of whoever ran this copy, it must not get into a release
    & "$env:SystemRoot\System32\tar.exe" -a -cf $archive --exclude 'Safelight/Data' -C dist Safelight
    if ($LASTEXITCODE -ne 0) { throw 'Cannot create the archive.' }
    Write-Host "Archive: $PSScriptRoot\$archive"
    Write-Host "SHA-256: $((Get-FileHash $archive -Algorithm SHA256).Hash.ToLower())"
}
