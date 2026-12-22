# Builds the portable app into dist\Safelight.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-Location $PSScriptRoot

# .NET SDK 10: from PATH, or from the per-user folder used by dotnet-install.ps1
$dotnet = @('dotnet', "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe") |
    Where-Object { (Get-Command $_ -ErrorAction SilentlyContinue) -and ((& $_ --list-sdks) -match '^10\.') } |
    Select-Object -First 1
if (-not $dotnet) { throw '.NET SDK 10 not found. Get it from https://dotnet.microsoft.com/download' }

# libmpv is about 120 MB, so it is downloaded instead of being kept in git
$dll = 'native\libmpv-2.dll'
if (-not (Test-Path $dll)) {
    $tag = '2026-12-22-af4a2cd749'
    $name = 'mpv-dev-x86_64-20261222-git-af4a2cd749.7z'
    $url = "https://github.com/zhongfly/mpv-winbuild/releases/download/$tag/$name"
    $sha256 = 'ee9e408577ea08b9f4521d0ec5eeb2fab5784c8114358e2d27ebf0169b5cfdba'
    $tmp = 'obj\mpv'
    New-Item -ItemType Directory -Force native, $tmp | Out-Null
    Write-Host "Downloading $name"
    try { Invoke-WebRequest $url -OutFile "$tmp\mpv.7z" -UseBasicParsing }
    catch { throw "Cannot download $url ($_). If this release is gone, put libmpv-2.dll from another mpv-dev-x86_64 build into the native folder." }
    if ((Get-FileHash "$tmp\mpv.7z" -Algorithm SHA256).Hash -ne $sha256) { throw 'The checksum of the libmpv archive does not match.' }
    & "$env:SystemRoot\System32\tar.exe" -xf "$tmp\mpv.7z" -C $tmp libmpv-2.dll
    if ($LASTEXITCODE -ne 0) { throw 'Cannot unpack the archive. Unpack it with 7-Zip and put libmpv-2.dll into the native folder.' }
    Move-Item "$tmp\libmpv-2.dll" $dll
}

& $dotnet publish Safelight.csproj -c Release -o dist\Safelight
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Write-Host "Done: $PSScriptRoot\dist\Safelight\Safelight.exe"
