# Test-SwarmLab.ps1
# End-to-end run on the lab farm, everything inside the VMs (the host only drives them):
#   1. swarmbuild selftest on SWARM-DEV (parser, protocol, real compiles through an in-process helper)
#   2. demo\ built by plain MSBuild on SWARM-DEV alone (baseline)
#   3. demo\ built by 'swarmbuild build' with 0 local slots: every unit compiled on SWARM-W1 / SWARM-W2
#   4. demo\ built by CMake + Ninja with swarmbuild as the compiler launcher
# The three executables must print the same checksum. Needs New-SwarmLab.ps1, Install-DevToolchain.ps1 and the
# installer on every VM (Swarmbuild Developer on SWARM-DEV, helpers added; Helper service on SWARM-W*).
param([string]$VMName = 'SWARM-DEV')
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\SwarmLabCommon.ps1"

Copy-LabFolder $VMName (Join-Path $PSScriptRoot '..\demo') 'C:\SwarmLab\demo'

Invoke-LabGuest $VMName {
    $ErrorActionPreference = 'Continue'
    $tools = 'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools'
    cmd /c "`"$tools\VC\Auxiliary\Build\vcvars64.bat`" >nul 2>&1 && set" | ForEach-Object { if ($_ -match '^([^=]+)=(.*)$') { Set-Item "env:$($matches[1])" $matches[2] } }
    $env:PATH = "C:\Program Files\Swarmbuild;C:\Program Files\CMake\bin;$tools\Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja;$env:PATH"
    $msbuild = "$tools\MSBuild\Current\Bin\amd64\MSBuild.exe"
    $env:SWARMBUILD_MSBUILD = $msbuild      # no vswhere registration in the lab's copied Build Tools
    $sb = 'C:\Program Files\Swarmbuild\swarmbuild.exe'
    $demo = 'C:\SwarmLab\demo'
    Set-Location $demo

    function Step([string]$Title, [scriptblock]$Block) {
        Write-Output "`n=== $Title"
        $t = [Diagnostics.Stopwatch]::StartNew()
        & $Block 2>&1 | ForEach-Object { "$_" } | Where-Object { $_ -match 'error|warning|Swarmbuild:|checksum|online|offline|^local|^(ok|FAIL|skip|selftest)|Build succeeded|Linking|\bunit\d+\.cpp\b' -and $_ -notmatch 'Note: including' } | Select-Object -Last 40
        Write-Output ("--- {0}: {1:0.0} s, exit {2}" -f $Title, $t.Elapsed.TotalSeconds, $LASTEXITCODE)
    }

    Step 'selftest' { & $sb selftest }
    & $sb slots 0 | Out-Null
    Step 'status' { & $sb status }

    Remove-Item -Recurse -Force x64, build-ninja, out-local, obj-local, out-swarm, obj-swarm -ErrorAction SilentlyContinue
    $swarm = @('swarmdemo.vcxproj', '/nologo', '/v:m', '/p:Configuration=Release', '/p:Platform=x64', "/p:OutDir=$demo\out-swarm\", "/p:IntDir=$demo\obj-swarm\")
    Step 'baseline: plain MSBuild /MP on SWARM-DEV alone (4 vCPU)' { & $msbuild swarmdemo.vcxproj /m /nologo /v:m /p:Configuration=Release /p:Platform=x64 /p:OutDir=$demo\out-local\ /p:IntDir=$demo\obj-local\ }
    Step 'swarmbuild build, helpers only (2 x 2 vCPU)' { & $sb build @swarm }
    Step 'swarmbuild build again (incremental: nothing to compile)' { & $sb build @swarm }
    (Get-Item src\unit07.cpp).LastWriteTime = Get-Date
    Step 'swarmbuild build after touching unit07.cpp (one compile)' { & $sb build @swarm }
    & $sb slots 4 | Out-Null
    Step 'swarmbuild rebuild, helpers + 4 local slots' { & $sb build @swarm /t:Rebuild }
    & $sb slots 0 | Out-Null
    Step 'CMake + Ninja, swarmbuild as launcher' {
        cmake -S . -B build-ninja -G Ninja -DCMAKE_BUILD_TYPE=Release -DCMAKE_CXX_COMPILER=cl -DCMAKE_CXX_COMPILER_LAUNCHER=swarmbuild | Out-Null
        ninja -C build-ninja -j 8
    }
    Write-Output "`n=== checksums"
    foreach ($exe in "$demo\out-local\swarmdemo.exe", "$demo\out-swarm\swarmdemo.exe", "$demo\build-ninja\swarmdemo.exe") { "{0,-45} {1}" -f $exe, (& $exe) }
    Step 'status after' { & $sb status }
}
