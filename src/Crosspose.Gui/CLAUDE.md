# CLAUDE.md — Crosspose.Gui

See also: [root CLAUDE.md](../../CLAUDE.md)

## Purpose

Main WPF dashboard for Crosspose. Provides a container/image/volume management interface with sidebar navigation, launches Doctor.Gui and Dekompose.Gui as sub-tools.

Starts without Administrator (logs `event=gui.not_elevated`); only the Windows port proxy and firewall fixes need it, and they elevate Doctor themselves. `--screenshot <png>` renders the main window off-screen and exits (`Crosspose.Ui.GuiSnapshot`).

## Sidebar Views

- **Setup**: Charts (browse/pull Helm chart tgz files), Compose Bundles (dekomposed zip bundles ready for deployment)
- **Runtime**: Projects, Containers, Images, Volumes

## Windows

- **MainWindow.Kubernetes.cs** — Projects that are Kubernetes bundles (Target column): Deploy/Up/Down/Start/Stop/Restart via `KubernetesOrchestrator`, workloads panel (`PodsAsync`: the pods of the release's and the bundle's own workloads, matched by their selectors since bundles share a namespace; refreshed with the view, and it sets the Status column) and the selected pod's logs (`LogsAsync`).
- **MainWindow** — sidebar navigation, TreeView for containers grouped by project, ListView for images/volumes/charts, auto-refresh via `DispatcherTimer`, start/stop/remove actions, prune actions.
- **ContainerDetailsWindow** — container inspection: Logs (with timestamps), Inspect, Bind mounts, Exec, Stats tabs. Title shows container name. Image row has pencil-icon edit mode: fetches remote tags via `OciRegistryStore`, lets user pick/type a tag, writes the compose file, and calls `compose up -d` to recreate. Offline mode falls back to locally cached images. **Dev** tab (`ContainerDetailsWindow.Dev.cs`): for services with a dev profile, a folder field per mount point (pre-filled from the hint), Browse, Mount/Unmount, Reload, Watch and Debug toggles and a reload log; watchers live in `DevWatchHost` so they keep running after the window closes.
- **PortableModeWindow** — guided dialog to enable portable mode (shows data items to migrate with source→dest paths).
- **LogWindow** — real-time log viewer subscribed to `InMemoryLogStore`.
- **AboutWindow** — version info.

## Menus

**Tools menu:**
- Crosspose Doctor — launches `Crosspose.Doctor.Gui.exe` (output dir, falls back to PATH).
- Crosspose Dekompose — launches `Crosspose.Dekompose.Gui.exe` similarly.
- Docker Desktop — PATH search walking up from `docker.exe` location.
- Podman Desktop — shell execute.
- Enable/Disable Offline Mode — toggles `DoctorSettings.IsOfflineMode`, persists to `crosspose.yml`.
- Enable Portable Mode — opens `PortableModeWindow` (only shown when not already portable).

**View menu:**
- Enable Dark Mode / Enable Light Mode — toggles theme at runtime, persists to `compose.gui.dark-mode` in `crosspose.yml`.

## Dependencies

- `Crosspose.Core` — container runners, logging, configuration.
- `Crosspose.Ui` — shared WPF components (`AddChartSourceWindow`, `PickChartWindow`, `LogViewerControl`).
- `Crosspose.Doctor.Gui` — output copied to bin dir (not assembly reference).
- `Crosspose.Dekompose.Gui` — output copied to bin dir (not assembly reference).
- `FluentIcons.Wpf` — icon set.
- Dark/light theme support via `Themes/Colors.Dark.xaml` and `Colors.Light.xaml`.
- `ComposeOrchestrator` — passed to `ContainerDetailsWindow` for image tag apply.
