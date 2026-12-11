# Swarmbuild

Distributed C/C++ compilation for MSVC on Windows, in the spirit of Incredibuild, distcc and FASTBuild: your build
runs as usual, but every translation unit is compiled on the helper machines of a small build farm, and the objects
come back to your machine for the link.

![icon](docs/icon.png)

## How it works

```
developer machine                                         helpers (Windows service, no Visual Studio)
 MSBuild / Ninja ──> swarmbuild (cl.exe stand-in)          ┌──────────────────────┐
                      1. preprocess locally (cl /P)        │ swarmbuild agent     │
                      2. ask the coordinator for a slot ──>│ 3. compile the .i     │
                         (monitor, 127.0.0.1:31801)        │    with the uploaded  │
                      4. write the .obj, print diagnostics │    cl.exe toolchain   │
                                                    <──────┤    (TCP 31800)        │
                                                           └──────────────────────┘
```

* **Preprocess locally, compile remotely.** Headers never leave your machine as files: each source is preprocessed
  here (`cl /P`, a fraction of the compile time) and the self-contained result is sent to a helper.
* **Helpers need no compiler install.** The first job from a toolchain uploads `cl.exe` and its DLLs (~40 MB,
  compressed) to the helper, which caches it by identity; later jobs reuse it. Different VS versions coexist.
* **Debug info goes into the objects** (`/Zi` becomes `/Z7`), so there is no shared PDB server; the linker still
  produces your PDB. MSBuild incremental builds keep working: the stand-in is installed as `msbuild\cl.exe`, so the
  file tracker writes the usual `CL.*.tlog` files.
* **Diagnostics name your files**: sources and include folders are made absolute before preprocessing, so every
  `#line` (and `__FILE__`) is an absolute path wherever the unit compiles.
* **Scheduling**: the coordinator (inside the tray monitor) hands out helper slots first, then local slots. Any network
  failure falls back to a local compile; compile errors are reported like a local build, with your file paths.
* **Monitor**: an Incredibuild-style timeline, one lane per slot (blue running, green done, yellow warnings, red
  errors), plus the helpers' state.

## Install

Download the installer from the [website](https://sunlayggx.github.io/swarmbuild/). It first asks for the install mode:

* **For all users** (admin): `C:\Program Files\Swarmbuild`, every role below.
* **For me only** (no admin): `%LOCALAPPDATA%\Programs\Swarmbuild`, your Start menu, your `PATH` and sign-in, your own
  farm key. Developer machine only: a helper needs admin for its firewall rule and service. To change the mode later,
  uninstall first (Setup reuses the mode of an existing install).

Then pick a setup type:

* **Developer machine**: compiler wrapper, coordinator and monitor (optionally started at sign-in, added to `PATH`).
* **Helper only**: the agent, as a Windows service (LocalService account, starts with Windows) or at sign-in.
* The **farm key** page: leave it empty on the first machine to create a farm, then paste that key (Monitor >
  *Copy farm key*) on every other machine. Helpers only run jobs signed with it.

Uninstall from *Settings > Apps* (or *Programs and Features*): service, firewall rule, `PATH` entry, auto-start and
caches are removed. *Check for updates* in the monitor reads [latest.json](https://sunlayggx.github.io/swarmbuild/latest.json).

Silent helper install: `SwarmbuildSetup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /COMPONENTS=agent /TASKS=agentservice /FARMKEY=<key>`
Silent developer install for the current user, no admin: `SwarmbuildSetup-x.y.z.exe /VERYSILENT /CURRENTUSER /FARMKEY=<key>`

## Use

```bat
swarmbuild agents add build-pc-2          :: or the IP; port 31800 by default
swarmbuild status

:: Visual Studio solutions and projects (MSBuild)
swarmbuild build MyGame.sln /p:Configuration=Release /p:Platform=x64

:: CMake + Ninja: swarmbuild is the compiler launcher
cmake -G Ninja -DCMAKE_CXX_COMPILER_LAUNCHER=swarmbuild -DCMAKE_C_COMPILER_LAUNCHER=swarmbuild ..
ninja -j 24
```

`swarmbuild slots <n>` sets how many compiles also run on your own machine (0 = helpers only).
Environment overrides: `SWARMBUILD_MSBUILD` (MSBuild.exe to use), `SWARMBUILD_CL` (real cl.exe for the MSBuild stand-in),
`SWARMBUILD_DISABLE=1` (pass every compile straight to cl.exe).
`swarmbuild help` lists every command; `swarmbuild selftest` checks the parser, the protocol and a real compile.

Compiles that cannot be distributed run locally, unchanged: precompiled headers (`/Yc`, `/Yu`), C++ modules,
`/analyze`, assembly listings, browse info, compile+link in one command.

## Security model

* Every request and reply is authenticated with HMAC-SHA256 over the farm key and two fresh nonces (no replay, no
  tampering). Traffic is **not encrypted**: preprocessed sources travel in clear over your LAN.
* A helper runs the compiler a farm member uploads: anyone with the farm key can run code on the helpers as
  `LocalService`. Treat the key like a password and keep helpers on a trusted network.
* The key lives in `%ProgramData%\Swarmbuild\farm.key` (written by the installer; readable by local users), or for a
  "for me only" install in `%LOCALAPPDATA%\Swarmbuild\farm.key`, which wins for that account.

## Lab: the Hyper-V test farm

`lab\` builds a three-VM farm on one Hyper-V PC, on its own merged copy of a Windows 10/11 base disk that signs in
automatically (`SWARMLAB_BASE_VHDX`, admin credential from `Export-Clixml` in `SWARMLAB_CREDENTIAL`). Everything runs
inside the VMs, driven from the host through PowerShell Direct and the Hyper-V screen/input APIs:

| VM | Role |
|---|---|
| `SWARM-DEV` (4 vCPU) | developer machine: VS Build Tools copied in by `Install-DevToolchain.ps1`, runs the builds and the monitor |
| `SWARM-W1`, `SWARM-W2` (2 vCPU each) | helpers: only Swarmbuild, as a service |

```powershell
.\lab\New-SwarmLab.ps1            # create + start (rename guests)
.\lab\Install-DevToolchain.ps1    # Build Tools + Windows SDK + CMake into SWARM-DEV
.\lab\Test-SwarmLab.ps1           # install Swarmbuild everywhere, build demo\ on the farm, collect the evidence
.\lab\New-SwarmLab.ps1 -Remove    # delete the VMs
```

`demo\` is a dummy C++20 project of 24 deliberately heavy translation units (MSBuild `swarmdemo.vcxproj` and CMake).

Results of `Test-SwarmLab.ps1` (2026-12-10, Release x64, 25 sources; all three VMs share one 16-thread PC with other VMs):

| Build | Time | Where the units compiled |
|---|---|---|
| plain MSBuild `/MP` on SWARM-DEV (4 vCPU) | 91.8 s | SWARM-DEV |
| `swarmbuild build`, 0 local slots | 95.3 s | SWARM-W1 13, SWARM-W2 12 |
| `swarmbuild build` again (incremental) | 3.4 s | nothing to compile |
| after touching one source | 16.2 s | SWARM-W1 1 |
| `swarmbuild build /t:Rebuild`, 4 local slots | 81.4 s | SWARM-W1 6, SWARM-W2 4, local 15 |
| CMake + Ninja `-j 8`, swarmbuild as launcher | 92.6 s (with configure) | helpers |

The three executables print the same checksum. The VMs take their CPU from the same physical machine, so this lab
proves the distribution, not a speed-up: real gains come from helpers that are separate machines.

## Build from source

Requirements: .NET SDK (any recent one; the apps target .NET Framework 4.8, which every Windows 10/11 has) and
Inno Setup 6. `.\build.ps1` produces `out\bin` and `out\installer\SwarmbuildSetup-<version>.exe`. The version lives
in `src\Directory.Build.props`.

## License

MIT
