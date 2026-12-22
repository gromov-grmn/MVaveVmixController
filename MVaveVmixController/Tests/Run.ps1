param([switch]$Pocket)
$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$work=New-Item -ItemType Directory -Path (Join-Path $env:TEMP ([guid]::NewGuid().ToString()))
Copy-Item ../MVaveVmixController/*.cs,../MVaveVmixController/*.csproj,../MVaveVmixController/*.xaml,./Tests.cs -Destination $work
dotnet build $work -c Release -p:StartupObject=MVaveVmixController.Tests -p:OutputType=Exe --self-contained true
if($LASTEXITCODE){throw 'build failed'}
$mode=if($Pocket){"--pocket"}else{"--offline"}
& "$work/bin/Release/net8.0-windows/win-x64/MVaveVmixController.exe" (Resolve-Path ..).Path $work.FullName $mode
if($LASTEXITCODE){throw 'tests failed'}
