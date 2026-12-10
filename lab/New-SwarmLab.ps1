# New-SwarmLab.ps1
# Test farm for Swarmbuild on its own standalone copy of a Windows 10/11 base disk (a differencing chain is merged into
# C:\VMs\SWARMBUILD\base.vhdx once; the source and the machine's other VMs are only read, never changed):
#   SWARM-DEV      the developer machine (4 vCPU, 6 GB): starts the builds, runs the monitor
#   SWARM-W1..N    small helpers (default 2 vCPU, 3 GB each)
#   .\New-SwarmLab.ps1                 create + start them, rename each guest to its VM name
#   .\New-SwarmLab.ps1 -Remove         delete the helper VMs and their disks (the base copy stays)
#   .\New-SwarmLab.ps1 -Stop           shut them down
param(
    [int]$Count = 2,
    [int]$Processors = 2,
    [int]$MemoryGB = 3,
    [switch]$Remove,
    [switch]$Stop
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\SwarmLabCommon.ps1"

$specs = @(@{ Name = 'SWARM-DEV'; Cpu = 4; Ram = 6 }) + @(1..$Count | ForEach-Object { @{ Name = "SWARM-W$_"; Cpu = $Processors; Ram = $MemoryGB } })
$names = @($specs | ForEach-Object { $_.Name })

if ($Remove -or $Stop) {
    foreach ($n in $names) {
        if (Get-VM -Name $n -ErrorAction SilentlyContinue) {
            Stop-VM -Name $n -Force -ErrorAction SilentlyContinue
            if ($Remove) {
                Remove-VM -Name $n -Force
                Remove-Item (Join-Path $LabRoot $n) -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }
    return
}

if (-not (Test-Path $LabBase)) {
    # One-time: merge the source chain into a standalone disk (reads the parent layers, never writes them).
    Convert-VHD -Path $LabSourceDisk -DestinationPath $LabBase -VHDType Dynamic
    Set-ItemProperty $LabBase -Name IsReadOnly -Value $true
}

foreach ($spec in $specs) {
    $n = $spec.Name
    if (Get-VM -Name $n -ErrorAction SilentlyContinue) {
        if ((Get-VM -Name $n).State -ne 'Running') { Start-VM -Name $n }
        continue
    }
    $dir = Join-Path $LabRoot $n
    New-Item -ItemType Directory -Force $dir | Out-Null
    $disk = Join-Path $dir 'system.vhdx'
    New-VHD -Path $disk -ParentPath $LabBase -Differencing | Out-Null
    New-VM -Name $n -Generation 2 -Path $LabRoot -MemoryStartupBytes ([int64]$spec.Ram * 1GB) -VHDPath $disk -SwitchName 'Default Switch' | Out-Null
    Set-VMMemory -VMName $n -DynamicMemoryEnabled $false
    Set-VMProcessor -VMName $n -Count $spec.Cpu
    Set-VMVideo -VMName $n -ResolutionType Single -HorizontalResolution 1920 -VerticalResolution 1080
    Set-VM -Name $n -AutomaticCheckpointsEnabled $false -AutomaticStartAction Nothing -AutomaticStopAction ShutDown
    Enable-VMIntegrationService -VMName $n -Name 'Guest Service Interface'
    Set-VMFirmware -VMName $n -EnableSecureBoot On -SecureBootTemplate MicrosoftWindows -FirstBootDevice (Get-VMHardDiskDrive -VMName $n)
    Start-VM -Name $n
    Write-Lab "$n created ($($spec.Cpu) vCPU, $($spec.Ram) GB)"
}

foreach ($n in $names) {
    Wait-LabGuest $n
    $current = Invoke-LabGuest $n { $env:COMPUTERNAME }
    if ($current -ne $n) {
        # Every clone carries the base's computer name: give each machine its own (shown in the monitor).
        Invoke-LabGuest $n { param($name) Rename-Computer -NewName $name -Force -WarningAction SilentlyContinue } $n
        Stop-VM -Name $n -Force
        Start-VM -Name $n
        Wait-LabGuest $n
    }
    $ip = Invoke-LabGuest $n { (Get-NetIPAddress -AddressFamily IPv4 | Where-Object { $_.PrefixOrigin -eq 'Dhcp' } | Select-Object -First 1).IPAddress }
    Write-Lab "$n ready, IP $ip"
}
