# Setup

## Prerequisites

Crosspose runs on Windows 10 or 11 (Pro, Enterprise or Education) with hardware virtualization enabled; on a VM, the VM size must support nested virtualization. Windows Server can run the Linux side, but Docker Desktop does not support it, so Windows containers are not available there.

Open Windows PowerShell with **Run as administrator** and run:

```powershell
irm https://raw.githubusercontent.com/andrewiankidd/crosspose/main/bootstrap.ps1 | iex
```

[bootstrap.ps1](../bootstrap.ps1) installs [Git for Windows](https://git-scm.com/download/win) (latest GitHub release) and the [.NET 10 SDK](https://dotnet.microsoft.com/download) (`dotnet-install.ps1`) if they are missing, checking that each download carries a valid publisher signature, clones crosspose into `%USERPROFILE%\crosspose` (set `$env:CROSSPOSE_DIR` first to choose another folder; an existing clone is updated), then runs Doctor with `--fix`. When it asks for a restart, restart and run the same command again.

To do the same by hand: install Git and the .NET 10 SDK, then from an elevated terminal:

```powershell
git clone https://github.com/andrewiankidd/crosspose
cd crosspose
dotnet run --project src/Crosspose.Doctor.Cli -- --fix
```

Doctor installs and configures everything else: WSL, the `crosspose-data` distro with Podman and podman-compose, Helm, and, once Windows containers are enabled, Docker Desktop and the Windows containers feature. It repeats its fixes until nothing changes. If Windows needs a restart (for example after enabling WSL), Doctor stops, says so and exits with code 3: restart, then run the same command again. Exit code 0 means every check passed.

Windows containers are off on a new install (`platforms: [linux]`). They are switched on automatically the first time you dekompose a chart that has Windows workloads; run Doctor with `--fix` again after that so it sets up Docker. Re-run Doctor any time your environment drifts (e.g. after a Windows update or Docker Desktop upgrade).

Doctor installs tools with winget. Where winget is blocked by policy, set `CROSSPOSE_NO_WINGET=1` and Doctor downloads Helm from get.helm.sh instead, checking its published SHA-256 (it also does this when a winget install fails).

## Configuration defaults

Crosspose stores its shared defaults in `%APPDATA%\crosspose\crosspose.yml`. Customise the `compose.wsl` section if you need different credentials for the dedicated `crosspose-data` WSL distro that Doctor provisions.

If a `.portable` file exists beside the executable, Crosspose switches to portable mode and uses `.\AppData\crosspose` next to the EXE instead of `%APPDATA%`. Existing data is moved into the portable folder on first launch (when the target does not already exist).

Add chart-specific translations under `dekompose.custom-rules` so Dekompose knows which local infra containers (SQL, Service Bus, Azurite, etc.) to spin up and which secrets to rewrite. When those infra entries expose host ports, Doctor will persist the matching `port-proxy:<port>@<network>` additional check to keep the Windows/WSL networking path healthy.
