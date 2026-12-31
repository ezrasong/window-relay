$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'obj\native'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install Visual Studio Build Tools with Desktop development with C++ and Windows SDK.' }
$header = Join-Path $out 'nvEncodeAPI.h'
if (!(Test-Path -LiteralPath $header)) {
    Invoke-WebRequest -UseBasicParsing -Uri 'https://raw.githubusercontent.com/FFmpeg/nv-codec-headers/n12.2.72.0/include/ffnvcodec/nvEncodeAPI.h' -OutFile $header
}
if ((Get-FileHash $header).Hash -ne '4677A397E3EC5300A6B38BF49CBA42BB63A922AB26F24BC63A05ED08857CBA16') {
    throw 'Unexpected NVENC header hash'
}
Push-Location $out
$originalPath = $env:Path
try {
    $env:Path = "$(Split-Path -Parent $vswhere);$originalPath"
    $env:WR_BUILD_VC = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
    $env:WR_BUILD_SRC = $PSScriptRoot
    & $env:ComSpec /d /c 'call "%WR_BUILD_VC%" >nul && cl /nologo /std:c++17 /O2 /MT /EHsc /W4 /LD /I. "%WR_BUILD_SRC%\Video.cpp" /link /OUT:WindowVideo.dll d3d11.lib dxgi.lib mfplat.lib mfuuid.lib wmcodecdspuuid.lib ole32.lib'
    if ($LASTEXITCODE) { throw 'Video build failed' }
} finally {
    $env:Path = $originalPath
    Remove-Item Env:WR_BUILD_VC, Env:WR_BUILD_SRC
    Pop-Location
}
