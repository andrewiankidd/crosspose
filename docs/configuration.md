# Crosspose Configuration

Crosspose keeps its shared configuration in `%APPDATA%\crosspose\crosspose.yml` (or `crosspose.yaml` if the `.yml` file does not yet exist). All components read from this single source via `Crosspose.Core.Configuration.CrossposeConfigurationStore`.

## Portable mode

If a `.portable` file exists beside the executable, Crosspose switches to portable mode and stores all app data under `.\AppData\crosspose` next to the EXE. On first launch in portable mode, existing data from `%APPDATA%\crosspose` and `%LOCALAPPDATA%\Crosspose\helm` is moved into the portable folder (when the target does not already exist). Enable portable mode from **Tools > Enable Portable Mode** in Crosspose.Gui.

## Schema overview

- `compose.output-directory` - Base folder for `dekompose` outputs (compose bundles). Defaults to `dekompose-outputs`.
- `compose.deployment-directory` - Root folder where GUI/CLI deployments extract compose projects before orchestrating them. Defaults to `crosspose-deployments`.
- `compose.log-file` - Override where the shared logger writes its file sink (`Crosspose.Core.Logging.CrossposeLoggerFactory`).
- `compose.gui.refresh-interval-seconds` - Refresh cadence for the main GUI views (defaults to 5 seconds).
- `compose.gui.dark-mode` - `true` to persist dark mode preference in Crosspose.Gui (toggled via **View > Enable Dark/Light Mode**).
- `compose.wsl.*` - Default distro/user/password that `Crosspose.Doctor.Core` uses for the dedicated WSL instance when no environment overrides exist.
- `platforms` - Container platforms in use: `[linux]`, `[windows]` or `[linux, windows]`. New installs default to `[linux]`: Doctor skips the Docker/Windows-container checks and Crosspose never calls Docker. A file without the key is treated as both platforms. When Dekompose converts a chart with Windows workloads while Windows is disabled, it adds `windows` and logs `event=platforms.windows_enabled`; run Doctor with `--fix` afterwards to set up Docker. Pass `--linux-only` to keep Windows off instead (the CLI then exits with code 2).
- `offline-mode` - `true` to suppress connectivity-requiring Doctor checks (Azure CLI, ACR auth). Toggle via **Tools > Enable/Disable Offline Mode** in Crosspose.Gui.
- `oci-registries` - Registry list maintained by `Crosspose.Core.Orchestration.OciRegistryStore`.
- `doctor.additional-checks` - Doctor-specific additional check keys (`azure-cli`, `azure-acr-auth-win:<registry>`, `azure-acr-auth-lin:<registry>`, `port-proxy:<listenPort>:<connectPort>@<network>`, etc.) that should always be enabled.
- `dekompose.custom-rules` - Optional chart-specific translation rules that describe the infrastructure Dekompose should provision plus the secret material to map into compose files.

## Sample `crosspose.yml`

```yaml
# Shared compose configuration
compose:
  # Folder where dekompose writes per-chart outputs (mirrored by the GUI)
  output-directory: dekompose-outputs
  # Where Crosspose extracts runtime deployments
  deployment-directory: crosspose-deployments

  # Optional log path for the shared logger file sink
  log-file: C:\Users\You\AppData\Roaming\crosspose\logs\crosspose.log

  gui:
    # Seconds between auto-refresh ticks in Crosspose.Gui
    refresh-interval-seconds: 5
    # Persist dark mode preference (toggled via View menu)
    dark-mode: true

  dev:
    # Folder that {workspace} in dev mount hints expands to; defaults to C:\git, else %USERPROFILE%\source\repos
    workspace-root: C:\git

  wsl:
    # Defaults for doctor/WSL tooling
    distro: crosspose-data
    user: crossposeuser
    password: crossposepassword
    # Opt-in, default false: make the distro's ext4.vhdx sparse so freed space goes back to the host.
    # WSL marks sparse VHDs unsafe (they can corrupt host NTFS and the distro's ext4); with this off,
    # Doctor's crosspose-wsl-instance check reports a sparse disk and its fix rewrites it non-sparse by
    # wsl --export/--import (no admin; needs free space about equal to the disk's data plus 2 GB).
    sparse-disk: false
    # Folder Doctor imports a new distro into (its disk is <disk-dir>\<distro>\ext4.vhdx). Default %APPDATA%\crosspose\wsl,
    # also in portable or bundle mode, so deleting or replacing an unzipped bundle never takes the distro with it.
    # A distro already registered stays where WSL has it; Doctor warns when that is inside a portable or bundle folder.
    disk-dir: '%APPDATA%\crosspose\wsl'
    # Compose provider podman runs in the distro: docker-compose (default) or podman-compose.
    # With docker-compose, Doctor installs the pinned official release (sha256-checked) to /usr/local/bin,
    # makes it podman's provider through a containers.conf.d drop-in, keeps the podman API socket running
    # (podman-api-socket; Alpine has no systemd), and podman-auth-persist copies podman sign-ins into
    # ~/.docker/config.json, which Docker Compose pulls with.
    compose-provider: docker-compose

# Container platforms in use (linux, windows). Doctor registers checks for the platforms the workloads use:
# the compose files of deployed projects plus the newest dekompose output. This setting is the fallback
# before anything is dekomposed or deployed; `Crosspose.Doctor.Cli --platform` overrides both for one run.
platforms: [linux]

# Suppress connectivity-requiring Doctor checks (Azure CLI, ACR auth)
offline-mode: false

# Optional Helm/OCI configuration and doctor flags (managed by the respective tools)
oci-registries: []
doctor:
  additional-checks:
    - azure-cli
    - port-proxy:1433:1433@dekompose-1234567890

# Dekompose translation profile
dekompose:
  custom-rules:
    - match: "*sample-app*"
      infra:
        - name: mssql
          image: mcr.microsoft.com/mssql/server:2022-latest
          ports:
            - 1433:1433
          environment:
            ACCEPT_EULA: Y
            SA_PASSWORD: P@ssw0rd!123
            MSSQL_PID: Developer
      secretKeyRefs:
        keyvault:
          - name: credentials-user-appdb-connection-string
            type: literal
            options:
              value: "Data Source={{INFRA[MSSQL].HOSTNAME}},1433;Initial Catalog=local-dev-sqldb-app;User ID=sa;Password={{INFRA[MSSQL].ENVIRONMENT[SA_PASSWORD]}};Encrypt=False"
```

### `dekompose.custom-rules`

Each rule is matched against the chart name (glob semantics). The rule can declare:

- `infra`: Containers Dekompose should scaffold in addition to the chart workloads. Infra definitions support `image`, `environment`, `command`, `volumes`, `os`, and `ports` just like compose. Host ports automatically trigger a `port-proxy:<listenPort>:<connectPort>@<network>` Doctor check so the Windows host forwards traffic from Docker to Podman. A named volume (`db_data:/var/lib/postgresql/data`) is declared in the infra compose file, so data such as a seeded database survives a recreate. Infra services carry the `crosspose.infra` label, and `crosspose up` leaves a running one as it is; pass `--recreate-infra` to recreate it.
- `secretKeyRefs`: Hierarchical namespaces (for example `keyvault`, `split-io`) that contain literal or file secrets. Secrets support `convert_from_base64` for binary blobs, and placeholders like `{{INFRA[MSSQL].ENVIRONMENT[SA_PASSWORD]}}` resolve to the infra values declared above. Use `{{INFRA[MSSQL].HOSTNAME}}` to point workloads at the right infra endpoint regardless of whether the workload runs in Docker (Windows) or Podman (WSL). If a value begins with a token (for example `value: "{{INFRA[MSSQL].HOSTNAME}},1433"`), wrap it in quotes; YAML plain scalars cannot start with `{`.
- `network-aliases`: extra DNS names on the compose network, keyed by compose service name (for example `reports-api: [reports.localhost]`). Other services on the same network reach the service under each alias; use a `*.localhost` alias when the same URL must also work from a browser on the host, since browsers resolve `*.localhost` to loopback.
- `host-names`: one name per compose service that containers and a browser on the host both reach it by (for example `web: web.localhost`), for URLs a browser follows such as sign-in redirects. The name becomes a network alias, the service's container ports are published on the same host port numbers (dekompose warns `event=dekompose.host_name.port_in_use` when one is taken), and URLs to the service from services of the same OS become `http://<name>:<container port>`. `<name>:<port>` (for example `reports-api: reports.localhost:8089`) publishes only that container port, on the same host port, for a service that listens on a second port. `target-os.<os>.host-names` holds names used only when that OS is targeted with `--target-os` (for example a name on port 80, which HTTP.sys holds on Windows).
- `depends-on`: extra start order keyed by compose service name (for example `web: [db-migrate]`). The service waits for each listed service of the same OS: `service_completed_successfully` for a job, `service_healthy` for a service with a healthcheck, otherwise `service_started`. Listed services that are not rendered are skipped.
- `url-overrides`: substring replacements applied to env values after port remapping, each `from` and `to` (an empty `to` blanks the match). Add `env: [NAME, ...]` to limit an entry to those env var names, for example to blank `http://not-deployed` only in the service roots an app skips when empty while other variables keep a value their entrypoints require.
- `shared-infra`: infra names defined for both OSes that a mixed render runs only once, valued `linux` or `windows` (for example `mssql: linux`). Services on the other OS reach the kept instance through the NAT gateway (Windows to Linux) or the WSL host (Linux to Windows), so both sides share one database or broker. Renders with `--target-os`, or charts whose workloads all share one OS, keep using their own instance.
- `restart-after`: services to restart once, keyed by compose service name, after any listed service finishes during `up` (for example `app: [register-plugins]`). Use it for a service that reads at startup what a later job writes, such as routes a registration job adds. Dekompose writes it to the compose file as `x-crosspose-restart-after`; on Podman, `up` waits for the listed service to finish, whatever its exit code, then recreates the service once, with the services that depend on it, since some images do not start a second time in the same container. A job that already finished in an earlier `up` does not trigger it.
- `kubernetes`: settings used only by `--runtime kubernetes`. `controllers` lists controllers the chart's custom kinds need to run, each `name`, `namespace` and `manifest` (the URL of its install manifest), for example Argo Rollouts for a chart whose workloads are Rollouts. `values` are helm values applied last. `infra` sets `memory` (limit and request) and `cpu` (limit) per infra entry, as Kubernetes quantities, for example `mssql: {memory: 3Gi}`, since SQL Server otherwise sizes itself to the whole node; compose output does not change. See [Kubernetes target](#kubernetes-target).
- `dev`: per-service dev mode profiles (mount points, local build, watch, debug, commands). See [Dev mode](helm-chart-authoring.md#dev-mode).
- `env`: (See the [Crosspose.Dekompose.Core doc](crosspose.dekompose.core/README.md)) list of environment rewrite rules that target the infra definitions.

### Kubernetes target

Experimental. `crosspose dekompose --runtime kubernetes` (Linux workloads only, so pair it with `--target-os linux` for a multi-OS chart) installs the chart itself instead of compose files. It still translates the render to compose under `_compose/`, and uses that translation for what a local cluster lacks. The output's `kubernetes/` folder holds:

- `chart/`: the chart, packaged with helm.
- `values/`: the values files of the render in helm order, including the `--profile` and `target-os` files.
- `cluster/secrets.json`: every Secret the chart's pods read that the chart does not create (normally synced from a vault), filled from `secret-key-refs`. A key no entry resolves is created empty and logged as `event=dekompose.kubernetes.secret_unresolved`.
- `cluster/infra.json`: a Deployment and Service per `infra` entry; an entry with `build` becomes an image built inside minikube.
- `cluster/volumes.json`: a PersistentVolumeClaim per named infra volume, mounted at the same path. Listed under `persistent`, so `crosspose down` keeps it, as compose keeps volumes.
- `cluster/aliases.json`: a Service under each compose service name that the chart has no Service for, with the container ports, so values written for compose (`http://<compose service>:<container port>`) work in the cluster.
- `crosspose.kubernetes.yml`: the manifest: release, namespace, chart, values, controllers, the chart's custom kinds, image builds, host names and URL rewrites.

`local-service-match` URLs in the render (`https://<env>-svc-<name>.<domain>`) become `url-rewrites`, as compose's `--remap-ports` rewrites them in env: each host an Istio VirtualService lists goes to its first route's destination Service, otherwise to the chart's Service `<name>`, at that Service's port. The chart builds these URLs in templates, so `up` replaces them in the rendered chart with a helm post-renderer plugin (`crosspose-url-rewrite`, installed in the distro); values stay as they are. A host with no Service in the profile, and an in-cluster `http://<svc>.default.svc.cluster.local` URL of a Service outside the profile, becomes `http://not-deployed` as in compose (`event=dekompose.kubernetes.url_rewrite_no_service`). `url-overrides` limited to `env` names then apply to those env values only, so for example a service root the app skips when empty is blanked.

`crosspose up --dir <output>` then, in the crosspose distro and as root:

1. Starts the minikube profile `crosspose` on the podman driver (containerd, every CPU, 70% of the distro's memory) when it is not running.
2. Copies Podman's registry sign-ins into the pull secret `crosspose-registry` and adds it to the namespace's service accounts.
3. Applies each controller's manifest and waits for it; a custom kind no controller serves gets a placeholder CRD, so the install is accepted and nothing acts on those objects (for example ExternalSecret, VirtualService).
4. Builds infra images, applies the cluster objects with compose-style `${VAR:-default}` expanded from the environment, and points cluster DNS at the host names (`host-names` and `network-aliases`).
5. Runs `helm upgrade --install`. A Job whose pod template changed cannot be patched, so when the upgrade names one it is deleted and the upgrade runs once more (`event=kubernetes.helm.job_replaced`). Then it forwards each `host-names` port from the distro so a browser on the host reaches it.
6. Helm starts every Job at once, without the sync-wave order Argo CD gives them, so a Job that calls a workload can fail before that workload is ready. When a Job of the release has failed, `up` waits up to 30 minutes for the namespace's Deployments to be Available and its Argo Rollouts Healthy, then creates each failed Job again once (`event=kubernetes.jobs.rerun`); the copies are kept under `.run/jobs/`.

Every `up` lifts the minikube node's pid limits: podman caps the node at 2048 and the node's systemd gives each container 15% of that (307 threads), which mono and SQL Server outgrow, so a container fails with "Cannot fork".

`crosspose stop --dir <output>` scales the project's Deployments, StatefulSets and Argo Rollouts to 0, keeping each count in the annotation `crosspose.io/replicas`, and waits up to 5 minutes for their pods to go, so a volume such as SQL Server's is free before the next start; with the cluster stopped there is nothing to do. `crosspose start --dir <output>` starts the cluster if needed, scales them back to the kept counts and restarts the host-name forwards. `crosspose restart --dir <output>` replaces their pods (`kubectl rollout restart`, `spec.restartAt` for Rollouts). Other releases in the cluster are not touched. `crosspose ps --dir <output>` lists the release's pods (workload, ready, status, restarts, age) and `crosspose logs --dir <output> [--workload <name>] [-- --tail N]` prints each pod's last lines (300 by default); `--workload` matches the workload or a pod-name prefix. `up` and `start` return once every host-name forward is listening (up to 30 s each; `event=kubernetes.forward_not_listening` otherwise).

`crosspose down --dir <output>` starts the cluster if it is stopped, then uninstalls the release and deletes the cluster objects; the cluster keeps running. The release goes in namespace `default`, which in-cluster URLs such as `service.default.svc.cluster.local` name. Doctor registers `kubernetes-tools-wsl` (installs minikube, kubectl and helm in the distro from their release URLs, checksums verified) and `minikube-cluster` (starts the profile) when a deployed or newest dekompose output is a Kubernetes bundle, or with `--platform kubernetes`.

### `doctor.additional-checks`

Doctor automatically honors the list saved in `crosspose.yml`:

- `azure-cli` - always on.
- `azure-acr-auth-win:<registry>` / `azure-acr-auth-lin:<registry>` - tracked per registry automatically when you add them via the GUIs.
- `lan-expose:<port>@<source CIDR>` - add by hand to let other machines reach a published stack port (for example `lan-expose:35500@10.250.0.0/16`). The Doctor fix adds a `netsh interface portproxy` from each LAN IPv4 address to `127.0.0.1:<port>` and an inbound firewall rule limited to the source range; the range is required.
- `port-proxy:<listenPort>:<connectPort>@<network>` - created by Dekompose whenever an infra definition exposes a Windows host port. The Doctor fix wires up `netsh interface portproxy` plus a firewall rule so Windows containers can reach Podman services.

You can author these keys manually or rely on Crosspose.Dekompose / Crosspose.Dekompose.Gui, which call `DoctorCheckRegistrar.EnsureChecks(...)` after each run.

## Bundles

A bundle is a folder someone else made ready to run: rendered compose files plus a `crosspose-bundle.yml` at its root.
Open it with `Crosspose.Gui.exe --bundle <folder>`, with **File > Open Bundle Folder...**, or by starting a
`Crosspose.Gui.exe` that sits inside the bundle (crosspose looks up to three folders above the exe). When the bundle
has a manifest, crosspose keeps its own data in the bundle's `.crosspose` folder (portable mode), so deleting the
bundle folder removes everything.

The bundle shows in **Compose Bundles**. If the crosspose WSL distro is missing, Doctor opens first. **Deploy** then:

1. signs podman (and docker, for Windows compose files) in to each `registries` entry not signed in yet; Azure
   Container Registry hosts use `az acr login --expose-token`, so run `az login` first;
2. generates the `secrets` once per bundle folder (kept in `.crosspose/state`), copies the files into the project
   and writes the environment values to the project's `.env`, which compose reads; a file the bundle already ships
   at that path is kept as it is;
3. starts the stack: runs the `deploy` step when the bundle has one, otherwise compose up on the compose files in
   name order;
4. runs the `hooks.postUp` steps in order from the bundle root, with the generated environment, and shows their output
   in **Logs**. Secret values in that output show as `***`.

The project name is `name`, so **Projects** shows the stack's status and **Down** works on it whichever way it
started.

From the command line, `crosspose deploy <bundle folder>` does the same, and `crosspose down --dir <bundle folder>`
removes the stack. After starting a Linux stack, `deploy` waits until nothing is Created or starting (up to 15 minutes, or five
minutes with no change; `--wait <minutes>` sets the limit, `--no-wait` skips it). It then lists each service that is not
running, is unhealthy, or is a `crosspose.job` that exited non-zero, and exits 1 if there is any.

```yaml
name: demo-stack            # project name
version: 1.2.3              # shown in the Version column
compose: compose            # folder with the docker-compose.*.yml files
registries: [example.azurecr.io]
secrets:
  - file: secrets/ids.pfx   # relative to the compose folder
    generate: self-signed-pfx
    subject: CN=localhost
    passwordEnv: IDS_CERT_PASSWORD   # optional: generated and added to the environment; without it, no password
  - file: secrets/flags.txt
    generate: text
    value: "# local feature flags"
  - env: DB_PASSWORD
    generate: password      # upper, lower, digit and one of _-. ; at least 20, defaults to 24
deploy:                     # optional: runs in place of compose up, same keys as a hook
  run: start.ps1
  args: [-NonInteractive]
  shell: pwsh
  timeoutMinutes: 90
hooks:
  postUp:
    - name: Seed
      run: scripts/seed.ps1 # relative to the bundle root
      args: [-Step, PostUp]
      shell: pwsh           # pwsh (falls back to powershell), powershell, or sh (runs in the WSL distro)
      timeoutMinutes: 30
```

A bundle carries no secret values: only what to generate.
