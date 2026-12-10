# build.ps1 - builds swarmbuild.exe + SwarmbuildMonitor.exe (out\bin) and the installer (out\installer).
param([switch]$NoInstaller)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$version = ([xml](Get-Content src\Directory.Build.props)).Project.PropertyGroup.Version
dotnet build src\monitor\SwarmbuildMonitor.csproj -c Release -o out\bin -nologo -v q
if ($LASTEXITCODE) { throw 'dotnet build failed' }
if ($NoInstaller) { return }

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found' }
& $iscc /Q "/DAppVersion=$version" installer\swarmbuild.iss
if ($LASTEXITCODE) { throw 'ISCC failed' }
Get-Item "out\installer\SwarmbuildSetup-$version.exe"
