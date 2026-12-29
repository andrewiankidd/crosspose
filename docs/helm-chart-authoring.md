# Helm Chart Authoring for Crosspose

Chart authors can bundle a `crosspose/` directory inside their Helm chart to ship local-dev defaults alongside the chart itself. Crosspose reads these files automatically when the chart is pulled, so users get a working local environment without any manual configuration.

## Directory layout

```
my-chart/
├── Chart.yaml
├── values.yaml
├── templates/
│   └── ...
└── crosspose/
    ├── values.yaml     # local-dev values (overrides chart defaults)
    └── dekompose.yml   # Dekompose rules for this chart
```

Both files are optional. Include neither, one, or both depending on what the chart needs.

## `crosspose/values.yaml`

A standard Helm values file. It should contain values suitable for local development — smaller resource requests, dev image tags, feature flags, and any settings that differ from the production defaults in the chart's root `values.yaml`.

```yaml
replicaCount: 1

image:
  tag: latest

resources:
  requests:
    cpu: 100m
    memory: 128Mi
```

## `crosspose/dekompose.yml`

Dekompose rules specific to this chart. The top-level key is `dekompose:`, and `match:` must equal the chart name as declared in `Chart.yaml`.

```yaml
dekompose:
  custom-rules:
  - match: my-chart          # must match Chart.yaml `name`
    infra:
    - name: mssql
      image: ''
      build:
        dockerfile_inline: |
          FROM mcr.microsoft.com/mssql/server:2022-latest
          USER root
          RUN apt-get update && apt-get install -y mssql-server-fts
          CMD /opt/mssql/bin/sqlservr
      environment:
        ACCEPT_EULA: Y
        SA_PASSWORD: P@ssw0rd!123
        MSSQL_PID: Developer
      ports:
      - 1433:1433
      healthcheck:
        test:
        - CMD-SHELL
        - /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$SA_PASSWORD" -Q "SELECT 1" -No || exit 1
        interval: 10s
        timeout: 5s
        retries: 5
        start_period: 30s
    secret-key-refs:
      keyvault:
      - name: credentials-db-connection-string
        type: literal
        options:
          value: Data Source={{INFRA[MSSQL].HOSTNAME}};Initial Catalog=local-dev-db;User ID=sa;Password={{INFRA[MSSQL].ENVIRONMENT[SA_PASSWORD]}};Encrypt=False
```

The crosspose WSL distro has no systemd, so crosspose runs Linux healthchecks itself. Like Docker, it runs the first one only once the container has been up for its `interval` (30s when unset), so a probe never races the service it checks.

See [configuration.md](configuration.md) for the full `dekompose.custom-rules` schema including `infra`, `secret-key-refs`, and placeholder syntax.

## How Crosspose uses these files

**Via the GUI (automatic):** When a chart is pulled through the Crosspose GUI, the `crosspose/` directory is extracted automatically and the files are written as named siblings next to the chart:

```
%APPDATA%\crosspose\helm-charts\
├── my-chart-1.2.0.tgz
├── my-chart-1.2.0.values.yaml     ← from crosspose/values.yaml
└── my-chart-1.2.0.dekompose.yml   ← from crosspose/dekompose.yml
```

The GUI then picks these up automatically when you select the chart for dekomposition. Existing sibling files are never overwritten, so local customisations are preserved across re-pulls.

**Via the CLI (manual extract):**

```powershell
helm pull oci://your-registry/my-chart --destination .
tar -xzf my-chart-1.2.0.tgz my-chart/crosspose
```

Then pass the extracted paths explicitly:

```powershell
dotnet run --project src/Crosspose.Dekompose.Cli -- `
  --chart my-chart-1.2.0.tgz `
  --values my-chart/crosspose/values.yaml `
  --dekompose-config my-chart/crosspose/dekompose.yml `
  --infra --remap-ports --compress
```

**Resource limits:** off by default, because a cloud size can be below what a local stack needs. With `--resource-limits` (Dekompose GUI: **Resource Limits**) a container's `resources` carry into its compose service: `limits.memory` becomes `mem_limit`, `requests.memory` becomes `mem_reservation` (Linux only; Windows containers take no reservation) and `limits.cpu` becomes `cpus` (`1536Mi` → `1536m`, `500m` → `0.5`). A chart that sets `resources: {}` leaves the service unlimited. A value that is not a Kubernetes quantity is skipped with `event=dekompose.resources_skipped`. To size a stack locally, set the limits in `crosspose/values.yaml` so only the local render uses them.

**Supplying external files:** The bundled files are defaults. You can always supply your own with `--values` and `--dekompose-config` regardless of whether the chart embeds a `crosspose/` directory. External files take precedence.

## Profiles

A chart can ship named profiles in `profiles/` so users pick a product instead of maintaining their own values files:

- `profiles/profiles.yaml` - the dependency graph: `profiles.<name>.requires` lists the profiles a product needs (resolved transitively), and `deprecated.<name>` marks a retired profile with the reason shown to the user.
- `profiles/values-none.yaml` - the all-off base, always applied first.
- `profiles/values-<name>.yaml` - only that product's own flags; its dependencies come from the graph.

```powershell
dotnet run --project src/Crosspose.Dekompose.Cli -- --chart mychart-1.2.0.tgz --profile app --values my-values.yaml
```

`--profile` is repeatable or comma-separated. Values are layered `none`, resolved profiles (dependencies first), then `--values`, so your own values always win. The files are plain Helm values, so `helm template -f` works with them directly. `--profile` needs a local chart directory or `.tgz`; pull OCI charts first.

## Dev mode

A rule can declare `dev:` profiles so developers can run their own build inside the stack: mount a local folder over a container path, or build the image from a local folder, then reload on change. Keys are compose service names (`<workload>-<container>`); each service has a `linux` and/or `windows` section, and the one matching the service's OS is used, because the images differ.

```yaml
custom-rules:
- match: my-chart
  dev:
    web-ui:
      linux:
        mounts:
        - target: /srv                    # container path to mount over
          hint: '{workspace}\web\dist'    # suggested host folder; {workspace} = compose.dev.workspace-root
        watch:
          action: restart                 # restart | recreate | rebuild | none
          debounce-ms: 750
          ignore: ['*.tmp']
      windows:
        mounts:
        - target: 'C:\crosspose-dev\ui'   # Windows cannot mount over a non-empty folder: mount beside it...
          read-only: true
        entrypoint: [powershell, -NoProfile, -Command, 'robocopy C:\crosspose-dev\ui C:\srv /E | Out-Null; & C:/caddy/start.ps1']
                                          # ...then copy into place and run the image's own entrypoint
    web-api:
      linux:
        build:                            # build from a local folder when a mount would skip build steps
          hint: '{workspace}\api\bin\Release'
          dockerfile: Dockerfile
        debug:                            # applied only while debugging is on
          ports: ['55555:55555']
          entrypoint: [mono, --debug, '--debugger-agent=transport=dt_socket,server=y,address=0.0.0.0:55555,suspend=n', app.exe]
        commands:                         # run on each change, before the watch action
        - name: stage
          run: ./stage.sh
          in: container                   # container (compose exec) or host (cmd, in the first mounted folder)
```

Dekompose writes, under `dev/` in the output:

- `docker-compose.<workload>.<os>.<service>.dev.yml`: a compose override with the bind mounts, the `build:` (tagged `crosspose-dev/<service>:local`, so leaving dev mode returns to the registry image), and a `develop.watch` section that `docker compose watch` also understands.
- `docker-compose.<workload>.<os>.<service>.debug.yml`: the debug overrides.
- `crosspose-dev.yml`: the manifest crosspose reads.

Host folders are compose variables (`${CROSSPOSE_DEV_<SERVICE>_<n>:?...}`), so the files are the same on every machine and do nothing until a mount is enabled. The overrides sit in `dev/` so a plain `up` never picks them up; crosspose appends them after the base files only for services in dev mode, and passes the folder as a Windows path to Docker or a `/mnt/<drive>` path to Podman.

Notes:

- `entrypoint`, `command`, `environment` and `user` in a profile replace the service's own while dev mode is on (and `debug` overrides them again). Use them to stage a mounted build: mount it beside the app folder, copy it in, then `exec` the image's entrypoint. That keeps scripts and swapped files the image put in the same folder, and leaves the host folder untouched. Compose interpolates `$` in these values, so write `$$` for a literal one.
- Windows containers cannot bind-mount over a folder the image already fills (the container fails to start with HCS error 0xc0370106): on Windows, mount into a new folder and copy. Linux can mount over a folder directly when nothing else the image needs lives there.
- Mount build output, not source: image entrypoints often rewrite files in place (placeholder substitution, config transforms), which is harmless on output but not on a source tree. Mounts are read-write unless `read-only: true`.
- The watcher runs on Windows: inotify does not see changes under `/mnt/c`, so Linux containers cannot watch a mounted Windows folder themselves.
- `restart` reruns the entrypoint; `recreate` creates a fresh container (use it when the entrypoint must not run twice over the same files); `rebuild` builds and recreates.

Use it from the GUI (container details, **Dev** tab: browse for each folder, Mount, Watch, Debug, Reload) or the CLI:

```powershell
crosspose dev ls --project my-chart
crosspose dev mount web-ui C:\git\web\dist --project my-chart
crosspose dev watch --project my-chart
crosspose dev debug web-api on --project my-chart
crosspose dev unmount web-ui --project my-chart
```

## Reference chart

The [Cross-Platform Helm Chart Hello World](https://github.com/andrewiankidd/CrossPlatformHelmChartHelloWorld) is a minimal chart that implements this standard. It bundles `crosspose/values.yaml` and `crosspose/dekompose.yml` and is used as the Crosspose integration test target.
