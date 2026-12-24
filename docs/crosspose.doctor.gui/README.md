# Crosspose.Doctor.Gui

## Overview
Crosspose.Doctor.Gui is a WPF shell around the prerequisite checks exposed by `Crosspose.Doctor`. It runs the same checks and fixes as the CLI, but with an interactive UI for status, remediation, and logs.

## Checks dashboard

![Doctor checks dashboard](../../assets/screencaps/crosspose-doctor-gui-main.png)

The dashboard runs the full suite of checks on load and shows:
- Name and description of the requirement.
- Pass/Fail/Warning result.
- Fix button when remediation is available.
- **Fix All** button to run all pending fixes in sequence.

When offline mode is active, an amber banner is shown at the top and connectivity-requiring checks (Azure CLI, ACR auth) are omitted.

Doctor runs without Administrator; the port proxy, firewall and service fixes say when they need it. Descriptions and results wrap, so a long result reads in full.

### A hung distro
A WSL VM can stop accepting new sessions while `wsl -l` still lists it as Running (`Wsl/Service/0x8007274c`). `crosspose-wsl-instance` asks the distro for a session with a 45-second limit and names this case; its Fix terminates the distro first, which recovers it (containers running in it stop). The checks below it fail while it is hung, so fix it first. The GUI's Kubernetes pods and logs use the same limit instead of waiting for ever.

![Doctor reporting a hung distro](../../assets/screencaps/crosspose-doctor-gui-hung-distro.png)

## Fix workflow
Fix opens a modal that streams output from the underlying command (winget install, WSL provisioning, `netsh interface portproxy`, etc.). The dialog stays locked until the command completes so you can re-run checks with a stable baseline. **Fix All** opens `FixAllWindow`, which runs each fixable failed check in sequence with combined output.

## Additional checks
Doctor.Gui reads `doctor.additional-checks` from `crosspose.yml`, which includes:
- `azure-acr-auth-win:<registry>`
- `azure-acr-auth-lin:<registry>`
- `port-proxy:<listenPort>:<connectPort>@<network>`

These are added automatically by Dekompose and the GUIs as needed.

## Log viewer
The log viewer surfaces `Crosspose.Core` diagnostics and the Doctor CLI output for troubleshooting and support capture.

## Related docs
- [Crosspose.Doctor.Core](../crosspose.doctor.core/README.md) for CLI behavior.
- [Setup](../setup.md) for installing prerequisites.
