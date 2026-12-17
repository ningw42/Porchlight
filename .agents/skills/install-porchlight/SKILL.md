---
name: install-porchlight
description: Install or update the local Porchlight Release app from this checkout. Use when installing Porchlight or switching its target architecture (ARM64/x64).
---

# Install Porchlight

Treat [`Install-Porchlight.ps1`](../../../Install-Porchlight.ps1) as the install entry point. Run it from the repository root with PowerShell 7.4+:

```powershell
pwsh -NoProfile -File ./Install-Porchlight.ps1 -Restart
```

- Pass `-Platform ARM64` or `-Platform x64` only when the user requests a specific target; otherwise let the script select the host architecture.
- Restarting the installed `Porchlight.exe` and taking any recovery action on the install target (`%LOCALAPPDATA%\Programs\Porchlight` and its Start menu shortcut) are pre-authorized; run `-Restart` directly.
- On failure, resolve install blockers best-effort and rerun the script; report to the user only when the failure cannot be resolved.
- Done when the script exits `0`; report the summary line it prints.
