# Shared helpers of the Swarmbuild lab scripts.
# The base: a Windows 10/11 VHDX (generalized or not) that signs in automatically, plus its admin credential saved with
# Export-Clixml (Get-Credential | Export-Clixml <file>, DPAPI: only this Windows account can read it).
$LabSourceDisk = if ($env:SWARMLAB_BASE_VHDX) { $env:SWARMLAB_BASE_VHDX } else { 'C:\VMs\TOOLS-QA\system.vhdx' }
$LabSourceCredential = if ($env:SWARMLAB_CREDENTIAL) { $env:SWARMLAB_CREDENTIAL } else { 'C:\VMs\TOOLS-QA\qa-credential.xml' }
$LabRoot = 'C:\VMs\SWARMBUILD'
$LabBase = Join-Path $LabRoot 'base.vhdx'
$LabCredentialPath = Join-Path $LabRoot 'guest-credential.xml'

function Write-Lab([string]$Message) { Write-Host "[swarm-lab $(Get-Date -Format HH:mm:ss)] $Message" }

function Get-LabCredential {
    # Guest account of the QA base (DPAPI file of this Windows account). Never print it.
    if (-not (Test-Path $LabCredentialPath)) { Copy-Item $LabSourceCredential $LabCredentialPath }
    Import-Clixml $LabCredentialPath
}

function Invoke-LabGuest([string]$VMName, [scriptblock]$Block, [object[]]$Arguments = @()) {
    Invoke-Command -VMName $VMName -Credential (Get-LabCredential) -ScriptBlock $Block -ArgumentList $Arguments
}

function Wait-LabGuest([string]$VMName, [int]$TimeoutMinutes = 10) {
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while ((Get-Date) -lt $deadline) {
        try {
            Invoke-LabGuest $VMName { Get-Service LanmanServer | Out-Null } | Out-Null
            return
        } catch { Start-Sleep -Seconds 5 }
    }
    throw "$VMName did not answer PowerShell Direct within $TimeoutMinutes minutes."
}

# ---- guest screen and input, from the host (Hyper-V thumbnail + synthetic devices: the host desktop never moves)
$LabEvidence = Join-Path $LabRoot 'evidence'
Add-Type -AssemblyName System.Drawing

function Save-LabScreen([string]$VMName, [string]$Name, [int]$Width = 1920, [int]$Height = 1080) {
    # Hyper-V thumbnail (RGB565) of the whole guest screen, to a PNG in the evidence folder; returns its path.
    New-Item -ItemType Directory -Force $LabEvidence | Out-Null
    $out = Join-Path $LabEvidence "$VMName-$Name"
    $ns = 'root\virtualization\v2'
    $vm = Get-CimInstance -Namespace $ns -ClassName Msvm_ComputerSystem -Filter "ElementName='$VMName'"
    $settings = Get-CimAssociatedInstance -InputObject $vm -ResultClassName Msvm_VirtualSystemSettingData | Where-Object { $_.VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' }
    $service = Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualSystemManagementService
    $r = Invoke-CimMethod -InputObject $service -MethodName GetVirtualSystemThumbnailImage -Arguments @{ TargetSystem = $settings; WidthPixels = [uint16]$Width; HeightPixels = [uint16]$Height }
    if ($r.ReturnValue -ne 0 -or -not $r.ImageData) { throw "Hyper-V thumbnail failed ($($r.ReturnValue)): is $VMName running?" }
    $data = [byte[]]$r.ImageData
    $bitmap = New-Object System.Drawing.Bitmap($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format16bppRgb565)
    try {
        $bits = $bitmap.LockBits((New-Object System.Drawing.Rectangle(0, 0, $Width, $Height)), [System.Drawing.Imaging.ImageLockMode]::WriteOnly, $bitmap.PixelFormat)
        for ($row = 0; $row -lt $Height; ++$row) {
            [Runtime.InteropServices.Marshal]::Copy($data, $row * $Width * 2, [IntPtr]($bits.Scan0.ToInt64() + $row * $bits.Stride), $Width * 2)
        }
        $bitmap.UnlockBits($bits)
        $bitmap.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
    } finally { $bitmap.Dispose() }
    $out
}

function Get-LabDevice([string]$VMName, [string]$Class) {
    $vm = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_ComputerSystem -Filter "ElementName='$VMName'"
    Get-CimAssociatedInstance -InputObject $vm -ResultClassName $Class
}

function Send-LabClick([string]$VMName, [int]$X, [int]$Y, [switch]$Double) {
    $mouse = Get-LabDevice $VMName Msvm_SyntheticMouse
    Invoke-CimMethod -InputObject $mouse -MethodName SetAbsolutePosition -Arguments @{ HorizontalPosition = $X; VerticalPosition = $Y } | Out-Null
    Start-Sleep -Milliseconds 120
    foreach ($i in 1..($(if ($Double) { 2 } else { 1 }))) {
        Invoke-CimMethod -InputObject $mouse -MethodName SetButtonState -Arguments @{ ButtonIndex = [uint32]1; IsDown = $true } | Out-Null
        Start-Sleep -Milliseconds 60
        Invoke-CimMethod -InputObject $mouse -MethodName SetButtonState -Arguments @{ ButtonIndex = [uint32]1; IsDown = $false } | Out-Null
        Start-Sleep -Milliseconds 90
    }
}

function Send-LabText([string]$VMName, [string]$Text) {
    Invoke-CimMethod -InputObject (Get-LabDevice $VMName Msvm_Keyboard) -MethodName TypeText -Arguments @{ AsciiText = $Text } | Out-Null
}

function Send-LabKey([string]$VMName, [int]$KeyCode) {
    Invoke-CimMethod -InputObject (Get-LabDevice $VMName Msvm_Keyboard) -MethodName TypeKey -Arguments @{ KeyCode = $KeyCode } | Out-Null
}

function Start-LabProgram([string]$VMName, [string]$Exe, [string]$Arguments = '', [switch]$Wait, [int]$TimeoutSeconds = 600, [switch]$Limited) {
    # On the guest desktop (auto signed-in User), through an interactive scheduled task: elevated, or not with -Limited.
    Invoke-LabGuest $VMName {
        param($exe, $arguments, $wait, $timeout, $limited)
        $name = 'SWARMLAB_' + [IO.Path]::GetFileNameWithoutExtension($exe)
        $action = if ($arguments) { New-ScheduledTaskAction -Execute $exe -Argument $arguments } else { New-ScheduledTaskAction -Execute $exe }
        $principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel $(if ($limited) { 'Limited' } else { 'Highest' })
        $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit (New-TimeSpan -Hours 4) -MultipleInstances Parallel
        Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Settings $settings -Force | Out-Null
        Start-ScheduledTask -TaskName $name
        if ($wait) {
            $deadline = (Get-Date).AddSeconds($timeout)
            Start-Sleep -Milliseconds 500
            while ((Get-ScheduledTask -TaskName $name).State -eq 'Running' -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
            (Get-ScheduledTaskInfo -TaskName $name).LastTaskResult
        }
    } @($Exe, $Arguments, [bool]$Wait, $TimeoutSeconds, [bool]$Limited)
}

function Copy-LabFolder([string]$VMName, [string]$HostPath, [string]$GuestPath) {
    # One tar through the Guest Service Interface, unpacked in the guest (thousands of small files).
    $tar = Join-Path $env:TEMP ("swarmlab-" + [guid]::NewGuid().ToString('N') + '.tar')
    tar.exe -cf $tar -C $HostPath .
    if ($LASTEXITCODE) { throw "tar failed for $HostPath" }
    try {
        Copy-VMFile -Name $VMName -SourcePath $tar -DestinationPath 'C:\SwarmLab\incoming.tar' -FileSource Host -CreateFullPath -Force
        Invoke-LabGuest $VMName {
            param($dest)
            New-Item -ItemType Directory -Force $dest | Out-Null
            tar.exe -xf C:\SwarmLab\incoming.tar -C $dest
            if ($LASTEXITCODE) { throw "untar failed into $dest" }
            Remove-Item C:\SwarmLab\incoming.tar
        } @($GuestPath)
    } finally { Remove-Item $tar -ErrorAction SilentlyContinue }
}
