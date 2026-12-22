# Sets up crosspose on a new Windows machine: Git, the .NET 10 SDK, a clone of crosspose, then Doctor --fix.
# Run in an elevated Windows PowerShell:
#   irm https://raw.githubusercontent.com/andrewiankidd/crosspose/main/bootstrap.ps1 | iex
# Optional: $env:CROSSPOSE_DIR (clone folder, default $HOME\crosspose). Safe to run again after a restart.

& {
    # No global 'Stop': Windows PowerShell 5.1 turns native stderr (git progress) into errors when output is redirected.
    $ProgressPreference = 'SilentlyContinue'
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    function Write-Step([string]$Message) { Write-Host "[crosspose-bootstrap] $Message" }

    function Stop-Bootstrap([string]$Event, [string]$Message) {
        Write-Host "[crosspose-bootstrap] event=bootstrap.$Event $Message" -ForegroundColor Red
        throw "crosspose bootstrap stopped: $Message"
    }

    function Update-SessionPath {
        $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
    }

    function Assert-Signed([string]$Path, [string]$Publisher) {
        $sig = Get-AuthenticodeSignature -FilePath $Path
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch [regex]::Escape($Publisher)) {
            Stop-Bootstrap 'signature_invalid' "$Path is not validly signed by $Publisher (status $($sig.Status))."
        }
    }

    $identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        Stop-Bootstrap 'not_elevated' 'Open Windows PowerShell with "Run as administrator" and run the same command again.'
    }

    $work = Join-Path $env:TEMP ('crosspose-bootstrap-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work -ErrorAction Stop | Out-Null
    Update-SessionPath

    if (Get-Command git -ErrorAction SilentlyContinue) {
        Write-Step "Git found: $(git --version)"
    } else {
        Write-Step 'Installing Git for Windows from its GitHub release...'
        $release = Invoke-RestMethod -Uri 'https://api.github.com/repos/git-for-windows/git/releases/latest' -Headers @{ 'User-Agent' = 'crosspose-bootstrap' } -ErrorAction Stop
        $asset = $release.assets | Where-Object { $_.name -match '^Git-[\d.]+-64-bit\.exe$' } | Select-Object -First 1
        if (-not $asset) { Stop-Bootstrap 'git_asset_missing' "No 64-bit installer in Git for Windows release $($release.tag_name)." }
        $installer = Join-Path $work $asset.name
        Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $installer -UseBasicParsing -ErrorAction Stop
        Assert-Signed $installer 'Johannes Schindelin'
        $p = Start-Process -FilePath $installer -ArgumentList '/VERYSILENT', '/NORESTART', '/SUPPRESSMSGBOXES' -Wait -PassThru -ErrorAction Stop
        if ($p.ExitCode -ne 0) { Stop-Bootstrap 'git_install_failed' "Git installer exit code $($p.ExitCode)." }
        Update-SessionPath
        Write-Step "Installed $(git --version)"
    }

    $dotnetDir = Join-Path $env:ProgramFiles 'dotnet'
    $hasSdk = (Get-Command dotnet -ErrorAction SilentlyContinue) -and (@(dotnet --list-sdks 2>$null) -match '^10\.')
    if ($hasSdk) {
        Write-Step '.NET 10 SDK found.'
    } else {
        Write-Step 'Installing the .NET 10 SDK with dotnet-install.ps1...'
        $script = Join-Path $work 'dotnet-install.ps1'
        Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $script -UseBasicParsing -ErrorAction Stop
        Assert-Signed $script 'Microsoft Corporation'
        & $script -Channel 10.0 -InstallDir $dotnetDir -ErrorAction Stop
        $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
        if (($machinePath -split ';') -notcontains $dotnetDir) {
            [Environment]::SetEnvironmentVariable('Path', "$machinePath;$dotnetDir", 'Machine')
        }
        Update-SessionPath
        if (-not (@(dotnet --list-sdks 2>$null) -match '^10\.')) { Stop-Bootstrap 'dotnet_install_failed' '.NET 10 SDK not found after install.' }
        Write-Step "Installed .NET SDK $(@(dotnet --list-sdks) -match '^10\.' -join ', ')"
    }

    $target = if ($env:CROSSPOSE_DIR) { $env:CROSSPOSE_DIR } else { Join-Path $HOME 'crosspose' }
    if (Test-Path (Join-Path $target '.git')) {
        Write-Step "Updating $target"
        git -C $target pull --ff-only
        if ($LASTEXITCODE -ne 0) { Stop-Bootstrap 'pull_failed' "git pull failed in $target; resolve local changes there and run again." }
    } else {
        Write-Step "Cloning crosspose into $target"
        git clone https://github.com/andrewiankidd/crosspose $target
        if ($LASTEXITCODE -ne 0) { Stop-Bootstrap 'clone_failed' "git clone into $target failed." }
    }

    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
    Write-Step 'Handing over to Doctor --fix...'
    Push-Location $target
    try {
        dotnet run --project src/Crosspose.Doctor.Cli -- --fix
        $code = $LASTEXITCODE
    } finally {
        Pop-Location
    }
    if ($code -eq 3) {
        Write-Step 'Restart Windows, then run the same bootstrap command again to finish setup.'
    } elseif ($code -eq 0) {
        Write-Step "Done. crosspose is in $target; see README.md for the quick start."
    }
}
