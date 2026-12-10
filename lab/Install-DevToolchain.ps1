# Install-DevToolchain.ps1
# Gives SWARM-DEV (the lab's developer machine) a C++ toolchain without the Visual Studio installer: copies this
# host's VS 2026 Build Tools, the Windows SDK headers/libs and CMake to the same paths, and registers the SDK.
# Helpers need none of this: Swarmbuild ships them the compiler it needs.
param([string]$VMName = 'SWARM-DEV')
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\SwarmLabCommon.ps1"

$buildTools = 'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools'
$kits = 'C:\Program Files (x86)\Windows Kits\10'
$sdk = '10.0.26100.0'

function Copy-LabItems([string]$Root, [string[]]$Items) {
    # Several sub-paths of one folder, as one tar, to the same path in the guest.
    $tar = Join-Path $env:TEMP ('swarmlab-' + [guid]::NewGuid().ToString('N') + '.tar')
    tar.exe -cf $tar -C $Root @Items
    if ($LASTEXITCODE) { throw "tar failed for $Root" }
    try {
        Copy-VMFile -Name $VMName -SourcePath $tar -DestinationPath 'C:\SwarmLab\incoming.tar' -FileSource Host -CreateFullPath -Force
        Invoke-LabGuest $VMName {
            param($dest)
            New-Item -ItemType Directory -Force $dest | Out-Null
            tar.exe -xf C:\SwarmLab\incoming.tar -C $dest
            if ($LASTEXITCODE) { throw "untar failed into $dest" }
            Remove-Item C:\SwarmLab\incoming.tar
        } @($Root)
    } finally { Remove-Item $tar -ErrorAction SilentlyContinue }
}

Write-Lab 'copying Build Tools (3.4 GB)'
Copy-LabItems $buildTools @('.')
Write-Lab "copying Windows SDK $sdk (headers, x64 libs, tools)"
Copy-LabItems $kits @("Include/$sdk", "Lib/$sdk/um/x64", "Lib/$sdk/ucrt/x64", "bin/$sdk/x64", 'Platforms', 'DesignTime', 'SDKManifest.xml')
Write-Lab 'copying CMake'
Copy-LabItems 'C:\Program Files\CMake' @('.')

Invoke-LabGuest $VMName {
    param($kits, $sdk)
    foreach ($view in 'HKLM:\SOFTWARE\Microsoft', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft') {
        $key = "$view\Microsoft SDKs\Windows\v10.0"
        New-Item -Force $key | Out-Null
        Set-ItemProperty $key -Name InstallationFolder -Value "$kits\"
        Set-ItemProperty $key -Name ProductVersion -Value ($sdk -replace '\.0$', '')
        Set-ItemProperty $key -Name ProductName -Value 'Microsoft Windows SDK for Windows'
        $roots = "$view\Windows Kits\Installed Roots"
        New-Item -Force $roots | Out-Null
        Set-ItemProperty $roots -Name KitsRoot10 -Value "$kits\"
        New-Item -Force "$roots\$sdk" | Out-Null
    }
} @($kits, $sdk)
Write-Lab 'toolchain ready'
