# CLAUDE.md — Crosspose.Dekompose.Gui

See also: [root CLAUDE.md](../../CLAUDE.md) | [Dekompose library](../Crosspose.Dekompose.Core/CLAUDE.md)

## Purpose

WPF GUI for Dekompose. Lets users select a Helm chart (local or from a configured repo/OCI source), pick values, and run conversion. Manages chart sources via a shared Add Chart Source dialog from `Crosspose.Ui`. Runs Doctor checks inline before conversion.

## Arguments

- `--chart <path>` / `-c <path>` — open with a pre-supplied chart tgz. When provided, source browsing rows are hidden and the chart field is pre-populated.
- `--values <file>` — shown values file; repeat to pass more files to the CLI.
- `--profile <a,b>` — fills the Profiles field. When a local chart has `profiles/` and no profile was given, `--auto-run` waits for the user to enter profiles and press Dekompose, then closes as auto-run does.
- `--target-os <linux|windows>` — preselects Target OS (default `mixed`: each workload on its own OS); linux or windows passes `--target-os` so the chart's target-os variant puts the stack on one OS.
- `--runtime <compose|kubernetes>` — preselects Target. kubernetes (experimental) offers Target OS mixed or linux only (no Windows variant); the CLI rejects Windows workloads. Arguments to the CLI are built by `DekomposeCommandLine` (Dekompose.Core, unit-tested).
- `--screenshot <png> [--screenshot-delay <s>]` — `Crosspose.Ui.GuiSnapshot`: renders the main window off-screen to a PNG and exits (all three GUIs).

## Windows

- **MainWindow** — chart source selection, values file picker, conversion execution.
- **AboutWindow** — version info.
- **AddChartSourceWindow** (from `Crosspose.Ui`) — dialog to add Helm repo or OCI registry as a chart source.

## Dependencies

- `Crosspose.Core`, `Crosspose.Dekompose`, `Crosspose.Doctor`, `Crosspose.Ui`
- Dark/light theme support via `Themes/Colors.Dark.xaml` and `Colors.Light.xaml`.
