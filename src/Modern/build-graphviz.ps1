# Stage the official Graphviz Windows x64 distribution. Can also run on a cross-publish host.
$ErrorActionPreference = 'Stop'
$version = '16.1.2'
$release = "https://gitlab.com/api/v4/projects/4207231/packages/generic/graphviz-releases/$version"
$archive = "windows_10_cmake_Release_Graphviz-$version-win64.zip"
$destination = Join-Path $PSScriptRoot 'Avalonia/obj/graphviz/win-x64'
$work = Join-Path ([System.IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $zip = Join-Path $work $archive
    $license = Join-Path $work 'COPYING'
    Invoke-WebRequest -Uri "$release/$archive" -OutFile $zip -UseBasicParsing
    Invoke-WebRequest -Uri "https://gitlab.com/graphviz/graphviz/-/raw/$version/COPYING" -OutFile $license -UseBasicParsing
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne '0924501672e796e05d3b6dd402d518e352ed28e9329dc668f40ce52357aa9f4b' -or
        (Get-FileHash $license -Algorithm SHA256).Hash -ne '0becf16567beb77fa252b7664631dd177c8f9a1889e48995b45379c7130e5303') {
        throw 'Graphviz download failed checksum verification.'
    }
    Expand-Archive -LiteralPath $zip -DestinationPath $work
    $bin = Join-Path $destination 'bin'
    New-Item -ItemType Directory -Path $bin -Force | Out-Null
    $source = Join-Path $work "Graphviz-$version-win64/bin"
    Copy-Item -Path "$source/dot.exe", "$source/*.dll", "$source/config8" -Destination $bin -Force
    Copy-Item -LiteralPath $license -Destination $destination -Force
    Set-Content -Path (Join-Path $destination 'SOURCE.txt') -Value "$release/graphviz-$version.tar.xz" -Encoding ASCII
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
