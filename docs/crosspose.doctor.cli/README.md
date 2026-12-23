# Crosspose.Doctor.Cli

Thin CLI entry point for the prerequisite checker. Runs all checks and optionally attempts automated fixes.

## Usage

```powershell
# Check prerequisites
dotnet run --project src/Crosspose.Doctor.Cli

# Attempt automated fixes for failed checks
dotnet run --project src/Crosspose.Doctor.Cli -- --fix

# Include additional checks (ACR auth, port proxy) from crosspose.yml
dotnet run --project src/Crosspose.Doctor.Cli -- --enable-additional

# Check only the Linux (WSL/Podman) prerequisites for this run
dotnet run --project src/Crosspose.Doctor.Cli -- --platform linux
```

## Flags

| Flag | Description |
|------|-------------|
| `--fix` | Run `FixAsync` on each failed check that supports it |
| `--enable-additional` | Load `doctor.additional-checks` from `crosspose.yml` |
| `--platform <linux\|windows\|both>` | Check only these container platforms for this run; overrides `platforms` in `crosspose.yml` without saving it. An unknown value exits 2. |

## Exit codes
- `0` — all checks passed.
- Non-zero — one or more checks failed. Use `--fix` to attempt remediation.

## Related docs
- [Crosspose.Doctor](../crosspose.doctor/README.md) for check catalogue and fix behavior.
- [Crosspose.Doctor.Gui](../crosspose.doctor.gui/README.md) for the interactive WPF interface.
