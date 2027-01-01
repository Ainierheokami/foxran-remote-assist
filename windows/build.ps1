# 用 Windows 自带的编译器编出 FoxranAssist.exe，不用装 SDK。-Tests 另外编一个只在开发时用的测试程序。
param([string]$Out = $PSScriptRoot, [switch]$Tests)
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$references = @('System.dll', 'System.Core.dll', 'System.Numerics.dll', 'System.Net.Http.dll', 'System.Web.Extensions.dll', 'System.Management.dll', 'System.Security.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Xaml.dll',
    'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll', 'WPF\UIAutomationTypes.dll', 'WPF\UIAutomationProvider.dll', 'WPF\UIAutomationClient.dll') | ForEach-Object { '/r:' + (Join-Path $framework $_) }
$assets = Join-Path $PSScriptRoot 'assets'
$common = @('/nologo', '/utf8output', '/codepage:65001', '/optimize+', '/unsafe', '/platform:anycpu', '/warn:3', "/win32manifest:$PSScriptRoot\app.manifest", "/win32icon:$assets\app.ico", "/resource:$assets\logo.png,logo.png", "/resource:$(Split-Path $PSScriptRoot)\CHANGELOG.md,CHANGELOG.md") + $references
$sources = @('Win.cs', 'Protocol.cs', 'Safe.cs', 'Seal.cs', 'Card.cs', 'Duplicate.cs', 'Peek.cs', 'Capture.cs', 'Parts.cs', 'Input.cs', 'Live.cs', 'Session.cs', 'Shell.cs', 'Update.cs', 'Styles.cs', 'Island.cs', 'Popup.cs', 'MainWindow.cs', 'Program.cs') | ForEach-Object { Join-Path $PSScriptRoot $_ }
& "$framework\csc.exe" $common '/target:winexe' "/out:$Out\FoxranAssist.exe" $sources
if ($LASTEXITCODE) { exit 1 }
if ($Tests) {
    & "$framework\csc.exe" $common '/target:exe' '/define:TESTS' '/main:FoxranAssist.Tests' "/out:$Out\AssistTests.exe" $sources "$PSScriptRoot\tests\Tests.cs" "$PSScriptRoot\tests\Stage.cs" "$PSScriptRoot\tests\Bench.cs"
    if ($LASTEXITCODE) { exit 1 }
}
Get-ChildItem $Out -Filter *.exe | ForEach-Object { "$($_.Name) $($_.Length)" }
