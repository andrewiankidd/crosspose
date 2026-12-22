# Crosspose

![logo](assets/logo.png)

Crosspose runs cross-platform Helm charts locally on Windows: it turns Helm/Kubernetes workloads into OS-split Docker Compose stacks and orchestrates Windows and Linux containers side-by-side on Docker Desktop and Podman in WSL, with cross-OS networking — hybrid Windows+Linux workloads without a mixed-OS Kubernetes cluster.

## About

Crosspose is a migration bridge designed to help teams adopt container technology gradually, without requiring a full Kubernetes infrastructure from day one. It is built around a clear exit strategy across three phases:

| Phase | Description |
|-------|-------------|
| **Phase 1 — Full Crosspose** | Hybrid Windows/Linux container orchestration. Use when your workload includes Windows containers that cannot run on Linux Kubernetes. Crosspose brokers Docker Desktop and Podman side-by-side. |
| **Phase 2 — Dekompose only** | Linux containers only; no Windows-specific tooling needed. Use Dekompose to convert Helm charts to compose files and run them with standard Docker or Podman. |
| **Phase 3 — Native Helm/minikube** | Crosspose is no longer needed. Run the original Helm chart directly against a local cluster. |

Each phase reduces dependency on Crosspose itself. The **Helm chart is the single source of truth throughout all phases** — the same chart that runs in production drives the local developer environment at every stage.

## Install

On a new machine, open Windows PowerShell as **Administrator** and run:

```powershell
irm https://raw.githubusercontent.com/andrewiankidd/crosspose/main/bootstrap.ps1 | iex
```

It installs Git and the .NET 10 SDK if missing, clones crosspose to `%USERPROFILE%\crosspose` and runs Doctor to set up WSL, Podman, Helm and Docker. Restart when asked and run it again. Details: [docs/setup.md](docs/setup.md).

## Quick start (GUI)

Open your IDE or terminal as **Administrator**, then:
```powershell
dotnet run --project src/Crosspose.Gui
```

Running elevated lets Doctor auto-configure port proxies and restart services without per-operation UAC prompts.

## Quick start (CLI)

Full worked example using the [cross-platform hello world chart](https://github.com/andrewiankidd/CrossPlatformHelmChartHelloWorld):

```powershell
# 1) Pull the chart from GHCR
helm pull oci://ghcr.io/andrewiankidd/charts/cross-platform-hello --destination .

# 2) Extract the crosspose config bundled inside the chart
#    (optional — the chart embeds defaults; supply --values / --dekompose-config
#    directly if you have your own files or want to override the bundled ones)
tar -xzf cross-platform-hello-0.4.0.tgz cross-platform-hello/crosspose

# 3) Dekompose — converts the Helm chart into OS-split compose files
#    with infrastructure services (MSSQL, Service Bus, Azurite)
dotnet run --project src/Crosspose.Dekompose.Cli -- `
  --chart cross-platform-hello-0.4.0.tgz `
  --values cross-platform-hello/crosspose/values.yaml `
  --dekompose-config cross-platform-hello/crosspose/dekompose.yml `
  --infra --remap-ports --compress

# 3b) The chart has Windows workloads, so step 3 enabled Windows containers; let Doctor set up Docker for them (run elevated)
dotnet run --project src/Crosspose.Doctor.Cli -- --fix

# 4) Deploy the latest bundle (re-deploying the same chart replaces its project in place)
dotnet run --project src/Crosspose.Cli -- deploy (Get-ChildItem $env:APPDATA\crosspose\dekompose-outputs\*.zip | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName

# 5) Bring it up (use the deployment path from step 4 output)
dotnet run --project src/Crosspose.Cli -- up --dir <deployment-path> -d

# 6) Fix port proxies and other infra (run elevated)
dotnet run --project src/Crosspose.Doctor.Cli -- --fix

# 7) Check container status
dotnet run --project src/Crosspose.Cli -- ps -a
```

Once healthy, open the Linux and Windows container ports shown in `ps` output — each serves an HTML page showing green/red connectivity checks for MSSQL, Service Bus, Azure Storage, and cross-OS peer communication.

### Run your own build in the stack (dev mode)

Add a `dev:` profile for a service to the chart's `dekompose.yml` rule, dekompose, deploy and `up` again (same project, same host ports; the running stack is updated in place), then mount your build output and reload after each change. For the hello chart's Linux service:

```yaml
      dev:
        hello-linux:
          linux:
            mounts:
            - target: /app
              hint: 'C:\dev\hello-linux'
            watch:
              action: restart
```

```powershell
dotnet run --project src/Crosspose.Cli -- dev mount hello-linux C:\dev\hello-linux --dir <deployment-path>
dotnet run --project src/Crosspose.Cli -- dev reload hello-linux --dir <deployment-path>   # or: dev watch
```

See [docs/helm-chart-authoring.md](docs/helm-chart-authoring.md#dev-mode) for Windows services, builds, commands and debugging.

## Screenshots

Crosspose GUI with both Linux and Windows hello world containers running and healthy:

![Crosspose GUI](assets/screencaps/crosspose-gui-containers-view.png)

Both containers report all four connectivity checks passing — MSSQL, Service Bus, Azure Storage, and cross-OS peer communication via NAT gateway bridging:

![Hello World Health Checks](assets/screencaps/hello-world-browser.png)

## Hello World Demo

The [Cross-Platform Helm Chart Hello World](https://github.com/andrewiankidd/CrossPlatformHelmChartHelloWorld) is a minimal chart designed to prove out all of Crosspose's features:

- **Helm chart conversion** — Deployments + Services split by OS into separate compose files
- **Infrastructure provisioning** — MSSQL, Azure Service Bus Emulator, and Azurite spun up automatically
- **Port proxy bridging** — Windows containers reach Linux services via NAT gateway, Linux containers reach Windows services via WSL host reverse proxy
- **URL remapping** — env vars rewritten with `${NAT_GATEWAY_IP}` and `${WSL_HOST_IP}` for cross-OS communication
- **Healthchecks and autoheal** — Doctor monitors container health and restarts stuck services

Each container serves a status page with green/red indicators for all four checks. When everything passes, both containers report HTTP 200 and show as healthy in the GUI.

## Testing

```powershell
# Unit tests (~170 tests)
dotnet test Crosspose.sln

# Integration test — pulls the hello world chart, dekomposes, deploys,
# and verifies both Linux and Windows containers report healthy
dotnet test src/Crosspose.Integration.Tests --filter Category=Integration
```

## Documentation

See [docs/](docs/) for detailed documentation including setup, configuration, per-project guides, and examples.
