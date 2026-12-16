param(
    [string] $Python = 'python',
    [string] $Stage = (Join-Path $PSScriptRoot 'dist\portable'),
    [string] $Archive = (Join-Path $PSScriptRoot 'dist\Govori-Windows-x64.zip'),
    [string] $PythonArchive
)
$ErrorActionPreference = 'Stop'
$version = '3.14.10'
$expected = '90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159'
$Stage = [IO.Path]::GetFullPath($Stage)
$Archive = [IO.Path]::GetFullPath($Archive)
if (Test-Path -LiteralPath $Stage) { throw "Choose an unused stage directory: $Stage" }
if (Test-Path -LiteralPath $Archive) { throw "Choose an unused archive path: $Archive" }
& $Python -I -B -c 'import struct,sys; sys.exit(0 if sys.version_info[:2]==(3,14) and struct.calcsize("P")==8 else 1)'
if ($LASTEXITCODE -ne 0) { throw 'Building the portable archive requires Python 3.14 x64 with pip.' }
New-Item -ItemType Directory -Path $Stage -Force | Out-Null
$runtime = Join-Path $Stage 'runtime'
$downloaded = -not $PythonArchive
if ($downloaded) {
    $PythonArchive = Join-Path $Stage "python-$version.zip"
    Invoke-WebRequest -UseBasicParsing -Uri "https://www.python.org/ftp/python/$version/python-$version-embed-amd64.zip" -OutFile $PythonArchive
}
if ((Get-FileHash -LiteralPath $PythonArchive).Hash -ne $expected) { throw 'Unexpected Python archive SHA-256.' }
Expand-Archive -LiteralPath $PythonArchive -DestinationPath $runtime
if ($downloaded) { Remove-Item -LiteralPath $PythonArchive }
@('python314.zip', '.', 'Lib\site-packages', 'import site') | Set-Content -LiteralPath (Join-Path $runtime 'python314._pth') -Encoding ascii
$dependencies = Join-Path $runtime 'Lib\site-packages'
& $Python -I -B -m pip --isolated --disable-pip-version-check install --index-url https://pypi.org/simple --only-binary=:all: --no-cache-dir --no-compile --target $dependencies -r (Join-Path $PSScriptRoot 'requirements.txt')
if ($LASTEXITCODE -ne 0) { throw 'Dependency installation failed.' }
# pip generates CLI launchers referring to the build machine's Python. The app
# imports the libraries directly, so the portable distribution excludes those.
foreach ($name in @('bin', 'Scripts')) {
    $scripts = [IO.Path]::GetFullPath((Join-Path $dependencies $name))
    if (!$scripts.StartsWith($Stage.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Unexpected package output path: $scripts"
    }
    if (Test-Path -LiteralPath $scripts) { Remove-Item -LiteralPath $scripts -Recurse -Force }
}
& (Join-Path $runtime 'python.exe') -I -B -c 'import av, ctranslate2, faster_whisper, httpx, numpy, onnx_asr; print("Portable runtime imports OK")'
if ($LASTEXITCODE -ne 0) { throw 'The portable interpreter could not load its dependencies.' }
& (Join-Path $PSScriptRoot 'build.ps1') -Output (Join-Path $Stage 'Govori.exe')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md'), (Join-Path $PSScriptRoot 'LICENSE'), (Join-Path $PSScriptRoot 'Govori-logo.svg') -Destination $Stage
$assets = New-Item -ItemType Directory -Path (Join-Path $Stage 'assets')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'assets\download-windows.svg'), (Join-Path $PSScriptRoot 'assets\download-portable.svg'), (Join-Path $PSScriptRoot 'assets\govori-screen.png') -Destination $assets.FullName
New-Item -ItemType Directory -Path (Split-Path -Parent $Archive) -Force | Out-Null
Compress-Archive -Path (Join-Path $Stage '*') -DestinationPath $Archive
Get-FileHash -LiteralPath $Archive
