<p align="center">
  <img src="Assets/readme/sanabi-launcher-logo.png" alt="SanabiLauncher" width="320">
</p>

A fork of the Space Station 14 launcher with privacy features and mod support, by **Sanabi** of the Sosaka MIC.

# Installation

Download from the [latest release](https://github.com/LaCumbiaDelCoronavirus/SanabiLauncher/releases/latest). The .NET runtime is included.

| System | File | Check the hash |
| --- | --- | --- |
| Windows (x64) | `SanabiLauncher_Windows.zip` | `Get-FileHash .\SanabiLauncher_Windows.zip` (PowerShell) |
| Linux (x86_64, ARM64) | `SanabiLauncher_Linux.zip` | `sha256sum SanabiLauncher_Linux.zip` |
| macOS (Apple Silicon, Intel) | `SanabiLauncher_macOS.zip` | `shasum -a 256 SanabiLauncher_macOS.zip` |

The hash should match the `sha256:` value next to the file on the release page. If it doesn't, download again.

### Windows

1. Right-click the zip > **Extract All**, into a folder you can write to (not `Program Files`).
2. Run `SanabiLauncher.exe`.

- SmartScreen warning (the exe isn't signed): **More info > Run anyway**.
- Nothing opens: run `console.bat` to see the error.

### Linux

```sh
unzip SanabiLauncher_Linux.zip -d SanabiLauncher-download
sh SanabiLauncher-download/install.sh
```

This installs to `~/.local/share/SS14.Launcher` and adds a menu entry. To skip installing, run `./SS14.Launcher` in the extracted folder.

- Nothing opens: run `~/.local/share/SS14.Launcher/SS14.Launcher` in a terminal to see which system library is missing.
- No `install.sh` in the zip (older release): extract it, then run these in the extracted folder. The Linux update and uninstall steps below don't apply.
  ```sh
  chmod +x SS14.Launcher bin_*/SS14.Launcher bin_*/loader/SS14.Loader
  ./SS14.Launcher
  ```
- NixOS (x86_64, Nix 2.27+): `nix run github:LaCumbiaDelCoronavirus/SanabiLauncher`
- Borderless-windowed patch not working: put SDL3 (e.g. from `libsdl3-dev`), or a symlink to it, in the launcher folder. Redo this after each update.

### macOS

1. Extract the zip and drag `SanabiLauncher.app` into **Applications**.
2. If macOS refuses to open it or calls it damaged (it isn't notarized): `xattr -dr com.apple.quarantine /Applications/SanabiLauncher.app`

### Updating

Close the launcher and game first. Accounts, settings and mods are kept.

- **Windows:** delete the old folder, then extract the new zip.
- **Linux:** run `install.sh` from the newly extracted zip. It replaces the install folder, including files you added.
- **macOS:** replace the app, then repeat the `xattr` step if needed.

### Uninstalling

- **Windows / macOS:** delete the folder / app.
- **Linux:** `sh ~/.local/share/SS14.Launcher/install.sh --uninstall`

Your data stays. Deleting it also affects the vanilla SS14.Launcher, which shares it:

- Windows: `%APPDATA%\Space Station 14\launcher` and `%LOCALAPPDATA%\Space Station 14\launcher`
- Linux: `~/.local/share/Space Station 14/launcher`
- macOS: `~/Library/Application Support/Space Station 14/launcher`

### Building from source

Needs Git and the .NET 10 SDK.

```sh
git clone --recurse-submodules https://github.com/LaCumbiaDelCoronavirus/SanabiLauncher.git
cd SanabiLauncher
dotnet build
dotnet run --project SS14.Launcher
```

Missing `Robust.LoaderApi`: `git submodule update --init --recursive`

# 🔒 Privacy: read this

The defaults aim to both protect your privacy and look like the vanilla [SS14.Launcher](https://github.com/space-wizards/SS14.Launcher) to servers. **Locking things down further usually makes you more private but easier to flag as a fork.**

### On by default

- **Vanilla identity:** requests that reach a game server report upstream's User-Agent (`SS14.Launcher/0.40.4.0`).
- **No server pings:** probing game servers before you connect is removed.
- **Fail-closed proxy:** with a proxy profile selected, nothing connects unless its proxies pass a probe. No direct fall-back, no local hostname lookups.
- **Vanilla request pattern:** upstream's `info.json` is requested at startup, as vanilla does.
- **Redacted logs:** launcher logs and crash reports replace your home directory with `~` and, by default, hide server/hub addresses and the launcher fingerprint.
- **Private data directory:** on Linux/macOS only your user can read it (`0700`).

### Optional settings

| Setting | Where | Effect | Detectability cost |
| --- | --- | --- | --- |
| Proxy profile | Proxy tab (per account) | Hides your IP from game servers, including game UDP | Low–medium (depends on proxy) |
| Spoof fingerprint | `SpoofFingerprint` | Randomises the `SS14-Launcher-Fingerprint` header per launch | Low |
| No fingerprint | `PassFingerprint` = off | Omits that header | Medium: vanilla always sends it |
| HWID spoof | Sanabi tab (`HwidPatchEnabled`) | Stable fake hardware ID, from a per-account seed | None listed (in-game) |
| Don't send HWID | `AllowHwid` = off | Withholds HWID from servers that ask | Medium |
| Start on login menu | `StartOnLoginMenu` | No hub/server/API calls until you choose | Low |
| No upstream mimicry | `MimicUpstreamRequests` = off | Skips the `info.json` request | **Higher**: a vanilla request is missing |
| Log redaction | `RedactLauncherLogs` (default on) | Keeps IDs/addresses out of shared logs | None (local only) |

`CVarName` settings are stored in `settings.db`. Environment variables:

- `SS14_LAUNCHER_OVERRIDE_LAUNCHER_INFO`: your own launcher-info mirror.
- `SS14_LAUNCHER_OVERRIDE_AUTH`: a different auth server.

> You can't be perfectly indistinguishable from vanilla: the fork hosts its launcher-info on its own domain, and custom hubs or proxies aren't vanilla behaviour.

# Features

- **Patch loader** ([mod template](https://github.com/LaCumbiaDelCoronavirus/TemplateSanabiMod)), compatible with [Marseyloader](https://github.com/ValidHunters/Marseyloader) patches ([example](https://github.com/ValidHunters/SubversionExamplePatch))
- **Built-in patches**, including HWID spoofing and borderless-windowed fullscreen (crashes the game outside Windows/Linux)
- **External mods** (`.dll`, resources, or `.zip`), individually selectable, up to 64. Open the mods folder from the Sanabi tab.
- **Hidden from the game:** patch and other launcher assemblies
- **Accounts:** tokens refresh only while an account is in use; usable logged out; per-account settings
- **Account seed:** keeps the spoofed HWID stable and also drives fingerprint spoofing
- **Network:** configurable hubs (default: only the official one; third-party hubs can be turned on); optionally start on the login page without fetching server statuses
- **UserData virtualisation** (AdminInfoSystem)

TODO: an API for mods to evade screengrabbing.

# Mod development

### Mod types

- **Folder:** a `Resources` folder (mounted into the game) and an optional `.dll`.
- **Zip:** the same, compressed. 45 MiB limit.
- **Standalone `.dll`:** placed in the mods folder; loads only the assembly.

### Entry point

Your main assembly needs a static class with no namespace, named `PatchEntry`, `ModEntry` or `MarseyEntry`.

It may have a static `Entry` method with any of these parameters:

- none
- `Dictionary<string, Assembly>`: loaded game assemblies by name, normally `Content.Client`, `Content.Shared`, `Robust.Client`, `Robust.Shared`
- `string`: path where mod data is stored (make sure your mod's folder exists)
- both, dictionary first

It may also have a static, parameterless `AfterEntitySystemsLoaded`, called once all `EntitySystem`s have loaded. Resolving an entity system before that throws.
