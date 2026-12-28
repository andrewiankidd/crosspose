# CLAUDE.md — Crosspose.Dekompose.Cli

See also: [root CLAUDE.md](../../CLAUDE.md) | [Dekompose library](../Crosspose.Dekompose.Core/CLAUDE.md)

## Purpose

Thin CLI entry point for Dekompose. Parses args, reads chart metadata via `TryReadChartInfo` (matches only root-level `Chart.yaml` to avoid subchart names), invokes `HelmTemplateRunner` + `ComposeGenerator`, optionally compresses output. `ChartInfo` carries both the internal chart name and `TgzName` (derived from the tgz filename) so rule matching works against either.

## Arguments

- `--chart <path>` — Helm chart directory or OCI reference.
- `--chart-version <v>` — optional chart version for helm.
- `--values <file>` — values file; repeat for more (later files win).
- `--profile <a,b>` — chart profiles from the chart's `profiles/profiles.yaml`; an OCI or repo chart reference is pulled first to read them.
- `--runtime <compose|kubernetes>` — `kubernetes` writes a `kubernetes/` bundle (`KubernetesBundleWriter`; compose translation kept under `_compose/`) that `crosspose up` installs on minikube. Linux workloads only.
- `--dekompose-config <file>` — optional dekompose.yml to merge.
- `--manifest <file>` — pre-rendered manifest (skips helm).
- `--output <dir>` — output folder.
- `--compress` — zip the output and remove the folder (Kubernetes bundles included, via `CompressOutputFolder`).
- `--infra` — scaffold supporting infrastructure.
- `--remap-ports` — remap in-cluster service URLs to localhost.
- `--resource-limits` — carry chart `resources` into compose limits (off by default).
- `--help`, `--version`

## Dependencies

- `Crosspose.Core`, `Crosspose.Dekompose`
