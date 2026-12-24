# Builds native\safelight-thumbs.dll, the pictures in Explorer: thumbs.c with libwebp inside.
# The compiler is Zig, a portable one. Called by build.ps1 in the folder above.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Set-Location "$PSScriptRoot\.."

$thumbs = 'native\safelight-thumbs.dll'
if (-not (Test-Path $thumbs) -or (Get-Item $thumbs).LastWriteTime -lt (Get-Item 'thumbnails\thumbs.c').LastWriteTime) {
    $tmp = 'obj\thumbs'
    New-Item -ItemType Directory -Force native, "$tmp\zig", "$tmp\libwebp" | Out-Null
    foreach ($f in @(
        @('https://ziglang.org/download/0.17.1/zig-x86_64-windows-0.17.1.zip', 'zig', 'b03f477a1943673e02aca0f570e8030dffd536ce1f45cbc4d3326ec31159562e'),
        @('https://storage.googleapis.com/downloads.webmproject.org/releases/webp/libwebp-1.6.0.tar.gz', 'libwebp', 'e4ab7009bf0629fd11982d4c2aa83964cf244cffba7347ecd39019a9e38c4564'))) {
        $file = "$tmp\" + ($f[0] -split '/')[-1]
        if (-not (Test-Path $file)) {
            Write-Host "Downloading $($f[0])"
            Invoke-WebRequest $f[0] -OutFile $file -UseBasicParsing
        }
        if ((Get-FileHash $file -Algorithm SHA256).Hash -ne $f[2]) { throw "The checksum of $file does not match." }
        & "$env:SystemRoot\System32\tar.exe" -xf $file -C "$tmp\$($f[1])" --strip-components=1
        if ($LASTEXITCODE -ne 0) { throw "Cannot unpack $file." }
    }
    $lib = "$tmp\libwebp"
    $sources = @('thumbnails\thumbs.c', "$lib\src\demux\demux.c", "$lib\src\demux\anim_decode.c") + (Get-ChildItem "$lib\src\dec\*.c", "$lib\src\dsp\*.c", "$lib\src\utils\*.c" | ForEach-Object { $_.FullName })
    & "$tmp\zig\zig.exe" cc -target x86_64-windows-gnu -shared -O2 -s -DNDEBUG -DWEBP_USE_THREAD -Wno-dll-attribute-on-redeclaration "-I$lib" "-I$lib\src" -o "$tmp\safelight-thumbs.dll" $sources -lole32 -lgdi32 -luser32 -lshell32 -lmfuuid -luuid
    if ($LASTEXITCODE -ne 0) { throw 'Cannot compile safelight-thumbs.dll.' }
    Move-Item -Force "$tmp\safelight-thumbs.dll" $thumbs
}
