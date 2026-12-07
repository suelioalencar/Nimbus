# Microsoft Store (MSIX) package

Microsoft re-signs a package it certifies, so the Store build needs no code-signing certificate and shows no SmartScreen warning.

## Build

```powershell
powershell -ExecutionPolicy Bypass -File windows\packaging\build-msix.ps1 `
    -IdentityName "<Package/Identity/Name>" -Publisher "<Package/Identity/Publisher>" -PublisherDisplayName "<Publisher display name>"
```

Copy the three values from Partner Center → the product → **Product identity**. The result is `dist\Nimbus-<version>.0.msix` (unsigned). Upload it in a submission's *Packages* step.

The version comes from the newest `v*` git tag. Always bump it for a new submission: the Store rejects a version it has already seen, and the last number must stay 0.

## What differs from the installer build

| Area | Installer (Inno Setup) | Store (MSIX) |
|---|---|---|
| Updates | GitHub check + one-click installer | None in the app: the Store updates it (`PackageIdentity.IsPackaged`) |
| Start with Windows | Scheduled task / Startup shortcut | `NimbusStartup` start-up task from the manifest (`StartupManager`) |
| Window-button hook | DLL copied to `%LOCALAPPDATA%\Nimbus\hook` | DLL loaded straight from the package (writes to `%LOCALAPPDATA%` are private to a packaged app) |
| Terminal look, Linux commands, PATH | Optional tasks in `windows\installer\configure.ps1` | Not set up: a package cannot change other apps' settings or the user's PATH |
| Uninstall | Removes what `configure.ps1` changed | The Store removes the package |

## Before submitting

- **Restricted capability.** `runFullTrust` needs a justification in the submission notes: Nimbus is a desktop shell that manages other apps' windows, which a sandboxed app cannot do.
- **Hook into other apps.** The window buttons load `PearHook64.dll` into other programs with `SetWindowsHookEx`. Describe this plainly in the certification notes. Test it from the installed package, not from the build folder: other apps must be able to load the DLL from the package folder.
- **Listing.** Store images are in `docs\store`. The privacy policy URL is `https://github.com/suelioalencar/Nimbus/blob/main/PRIVACY.md`.
- **Try it first.** Sign a copy with a test certificate whose subject equals `-Publisher` (`-PfxPath`, `-PfxPassword`), trust it, and install. The Windows App Certification Kit (WACK) checks the package against Store policy before you submit.
