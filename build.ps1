param(
    [string] $Output = (Join-Path $PSScriptRoot 'Govori.exe'),
    [string] $Main = 'Govori.Program',
    [string] $ExtraSource,
    [switch] $Console
)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$options = @('/nologo', '/optimize+', '/utf8output', '/codepage:65001', '/platform:x64', ("/main:$Main"), ("/out:$Output"))
if ($Console) { $options += '/target:exe' } else { $options += '/target:winexe' }
foreach ($name in @('System.Xaml', 'System.Security', 'System.Web.Extensions', 'System.Net.Http')) {
    $options += '/reference:' + (Join-Path $framework "$name.dll")
}
foreach ($name in @('PresentationFramework', 'PresentationCore', 'WindowsBase', 'UIAutomationTypes')) {
    $options += '/reference:' + (Join-Path $wpf "$name.dll")
}
foreach ($name in @('Main.xaml', 'Logo.xaml', 'engine.py', 'locale-en.json')) {
    $options += '/resource:' + (Join-Path $PSScriptRoot $name) + ",$name"
}
$icon = Join-Path $PSScriptRoot 'Govori.ico'
if (Test-Path -LiteralPath $icon) { $options += "/win32icon:$icon" }
$options += @('App.cs', 'CassetteFilm.cs', 'IdleMascot.cs', 'Cloud.cs', 'GpuInfo.cs', 'Runtime.cs', 'UiLanguage.cs', 'MicrophoneRecording.cs', 'Updates.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
if ($ExtraSource) { $options += $ExtraSource }
& (Join-Path $framework 'csc.exe') @options
if ($LASTEXITCODE -ne 0) { throw "Compiler exited with code $LASTEXITCODE" }
