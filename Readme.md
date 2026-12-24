<p align="center">
  <img src="Assets/readme/sanabi-launcher-logo.png" alt="SanabiLauncher" width="320">
</p>

SanabiLauncher is a fork of the launcher for SS14.

It is a product of **Sanabi**, a top player of the Sosaka MIC (military-industrial complex): forged in the foundries of the Sosaka war machine, battle-tested on live servers, and shipped with the one rule every MIC contractor lives by: if it can't be quietly patched into the game, it isn't finished yet.

# 🔒 Privacy — READ THIS

SanabiLauncher has two goals that pull against each other:

1. **Protect your privacy** — minimise what you reveal to game servers, the hub, and anyone on your network.
2. **Look exactly like the vanilla [SS14.Launcher](https://github.com/space-wizards/SS14.Launcher)** on the wire — so a server can't tell you are running a fork.

The defaults aim for *both at once*. **Locking things down further almost always makes you more private but *less* like vanilla — i.e. easier to flag as a fork.** Only you can judge that trade-off for the servers you play on. This section is the complete list; the launcher also shows a short version once, on first launch.

### What protects you already, out of the box

- **Vanilla network identity** — the User-Agent reports upstream's version string (`SS14.Launcher/0.40.4.0`), never the fork's, on every request that reaches a game server.
- **No server pings** — launcher-side probing of game servers before you connect is permanently removed, not merely disabled.
- **Fail-closed proxy** — while a proxy profile is selected, nothing connects unless its proxies pass a probe; there is no silent fall-back to a direct connection, and hostnames are never resolved locally when a proxy is active.
- **Request pattern matches vanilla** — the launcher deliberately issues the same startup request the vanilla launcher makes but that the fork otherwise wouldn't (upstream's `info.json`), so it isn't flagged by a *missing* request. Opt-out: `MimicUpstreamRequests`.
- **Log hygiene** — the persistent launcher log (the file you hand over for support) has your home directory collapsed to `~` (removing your OS username) and, by default, your server/hub addresses and launcher fingerprint redacted. Crash reports are redacted the same way.
- **Tight at-rest permissions** — on Linux/macOS the data directory (which holds your auth tokens, launcher fingerprint, HWID seed and proxy credentials) is locked to your user only (`0700`), so other local accounts can't read it.

### Maximising privacy (and increasing detectability)

| Setting | Where | Effect | Detectability cost |
| --- | --- | --- | --- |
| **Pick a proxy profile** | Proxy tab (per account) | Game servers never see your real IP; game UDP is relayed too | Low–medium (depends on proxy) |
| **Spoof launcher fingerprint** | `SpoofFingerprint` | Randomises the `SS14-Launcher-Fingerprint` header per launch | Low |
| **Stop sending the fingerprint** | `PassFingerprint` = off | Omits the header entirely | Medium — vanilla always sends it |
| **HWID spoof patch + account seed** | Sanabi tab (`HwidPatchEnabled`), per-account seed | Presents a stable-but-fake hardware ID | — (in-game) |
| **Don't send HWID** | `AllowHwid` = off | Withholds the HWID from servers that ask | Medium |
| **Start on the login menu** | `StartOnLoginMenu` | No hub/server/API call until you choose | Low |
| **Disable upstream mimicry** | `MimicUpstreamRequests` = off | One fewer request… | **Raises** detectability — now missing a vanilla request |
| **Keep logs redacted** | `RedactLauncherLogs` (default on) | Keeps IDs/addresses out of shared logs | None (local only) |

Settings shown as a `CVarName` live in the launcher's config DB (`settings.db`); the ones with a tab are in the UI. Advanced redirects via environment variables:

- `SS14_LAUNCHER_OVERRIDE_LAUNCHER_INFO` — point the launcher-info fetch at your own mirror.
- `SS14_LAUNCHER_OVERRIDE_AUTH` — use a different auth server.

> **The honest caveat:** perfect indistinguishability from vanilla is not achievable — the fork self-hosts its launcher-info on a game-infrastructure domain rather than upstream's, and any custom hub/proxy you add is, by definition, not something vanilla does. Route what you can through a proxy, and decide per server how much blending-in you are willing to trade for privacy.

# Installation Guide

Download the zip for your system from the [latest release](https://github.com/LaCumbiaDelCoronavirus/SanabiLauncher/releases/latest). The .NET runtime is included, so you don't need to install it.

| System | File |
| --- | --- |
| Windows (64-bit x86) | `SanabiLauncher_Windows.zip` |
| Linux (x86_64 or ARM64) | `SanabiLauncher_Linux.zip` |
| macOS (Apple Silicon or Intel) | `SanabiLauncher_macOS.zip` |

**Check the download (recommended).** The release page shows a `sha256:` value next to each file. Compare it with the one for your copy; if they differ, delete the file and download it again.

- Windows (PowerShell): `Get-FileHash .\SanabiLauncher_Windows.zip`
- Linux: `sha256sum SanabiLauncher_Linux.zip`
- macOS: `shasum -a 256 SanabiLauncher_macOS.zip`

### Windows

1. Right-click the zip and choose **Extract All**. Don't run anything from inside the zip.
2. Use a folder you can write to, such as `%LOCALAPPDATA%\Programs\SanabiLauncher`, not `Program Files`.
3. Run `SanabiLauncher.exe`. To get a shortcut, right-click it and choose **Send to > Desktop**.

The executable isn't code-signed, so SmartScreen may warn you. After checking the hash, choose **More info > Run anyway**. If nothing opens, run `console.bat` in the same folder to see the error.

### Linux

```sh
unzip SanabiLauncher_Linux.zip -d SanabiLauncher-download
sh SanabiLauncher-download/install.sh
```

This installs to `~/.local/share/SanabiLauncher` and adds SanabiLauncher to your application menu; you can then delete the zip and the extracted folder. To run it without installing, use `./SS14.Launcher` in the extracted folder.

The launcher uses your system's graphics, font and ICU libraries, which desktop distributions normally have. If it doesn't open, run `~/.local/share/SanabiLauncher/SS14.Launcher` in a terminal to see which one is missing.

**Older releases:** if the zip has no `install.sh`, the install, update and uninstall steps for Linux here don't apply to it. Extract it, then in the extracted folder run:

```sh
chmod +x SS14.Launcher bin_*/SS14.Launcher bin_*/loader/SS14.Loader
./SS14.Launcher
```

On NixOS (x86_64, Nix 2.27 or newer), use the flake instead: `nix run github:LaCumbiaDelCoronavirus/SanabiLauncher`.

### macOS

1. Extract the zip and drag `SanabiLauncher.app` into **Applications**.
2. The app isn't notarized, so macOS may refuse to open it or call it damaged. After checking the hash, run `xattr -dr com.apple.quarantine /Applications/SanabiLauncher.app` in Terminal, then open it.

### Updating

Close the launcher and the game first.

- **Windows:** delete the old program folder, then extract the new zip. Don't extract over the old one, as stale files can be left behind.
- **Linux:** extract the new zip into an empty folder and run its `install.sh`. This replaces the whole install directory, including any files you added to it.
- **macOS:** replace the app in **Applications**, then repeat the `xattr` command.

Your accounts, settings and mods are stored separately and survive updates.

### Uninstalling

Delete the program folder (Windows) or the app (macOS). On Linux, run `sh ~/.local/share/SanabiLauncher/install.sh --uninstall`.

Accounts, settings and mods stay in the data directory, which is **shared with the vanilla SS14.Launcher**, so deleting it affects both:

- Windows: `%APPDATA%\Space Station 14\launcher` and `%LOCALAPPDATA%\Space Station 14\launcher`
- Linux: `~/.local/share/Space Station 14/launcher`
- macOS: `~/Library/Application Support/Space Station 14/launcher`

### Building from source

You need Git and the .NET 10 SDK.

```sh
git clone --recurse-submodules https://github.com/LaCumbiaDelCoronavirus/SanabiLauncher.git
cd SanabiLauncher
dotnet build
dotnet run --project SS14.Launcher
```

In an existing clone, run `git submodule update --init --recursive` if the build can't find `Robust.LoaderApi`.

# Development

TODO:
- [ ] API for mods to evade screengrabbing measures
- [x] Test whether windowed-borderless mode actually works on linux
- - Tested: it doesn't work
  - **LINUX GODS**: Try downloading SDL3 library (`sudo apt install libsdl3-dev`, etc.) *into* the launcher directory OR making a symlink to an existing instance of SDL3 in the launcher folder. Launcher folder may be where you installed it, maybe there but `/bin`, who knows. Updating replaces that folder, so redo this afterwards.

Features include:
- Patchloader, with mod template here https://github.com/LaCumbiaDelCoronavirus/TemplateSanabiMod
- Compatible with [Marseyloader](https://github.com/ValidHunters/Marseyloader) patches [(example here)](https://github.com/ValidHunters/SubversionExamplePatch)
- - Comes with built-in patches including but not limited to:
- - - HWId spoof patch
    - Patch to replace RT's built-in fullscreen mode with a borderless-windowed mode. Will crash your game on any OS other than windows/linux.
- - Support for externally-loaded mod assemblies (`.dll`s, see button to open patch directory somewhere in Sanabi tab), can be selectively loaded (maximum of 64 mods in directory)
  - Support for externally-loaded resources
  - Support for all of that, compressed into a `.zip`
  - Suspicious launcher-related assemblies (e.g. patch assemblies) are hidden from the game
- Gives you access to tent for camouflage against drones
- - Account tokens are updated only for individual accounts, and only when they are in use
  - You can use the launcher when logged-out as if you are logged in
  - Option to start the launcher from the login page if you don't want to fetch statuses of servers on favourites tab and hubserver for whatever reason
  - Allows you to change the default hub API used for the server tabs (however it defaults to the [wizden hub *mirror*](https://github.com/LaCumbiaDelCoronavirus/SanabiLauncher/blob/9d340ad0998191e7b3b7f21a19bca162e6679af9/SS14.Launcher/ConfigConstants.cs#L43-L49))
  - Per-account settings; you can have settings be different values for specific accounts
  - - Account seed:
    - - When the HWId spoofing patch is enabled and active, the randomly generated HWId uses this seed to stay the same if the seed is the same.
      - Also used for spoofing of the launcher fingerprint; the unique header which the launcher sends in every HTTP request, that can be used as a vector of detection.
  - Options to disable aforementioned launcher fingerprint
  - Server pings are permanently disabled: the launcher probing game servers before you connect is a detection vector
- UserData virtualisation (AdminInfoSystem GEEEEEEEEEG)

Info for mod development:
- Mod with resources and optional DLL loaded into the game
- - Folder with
  - - optional `.dll` inside, being the loaded assembly, this is not required so if not found then nothing will happen
    - Folder named `Resources` inside, being the resources mounted to the game
- Packed mod with resources and optional DLL loaded into the game
- - Exactly the same as the above type of mod, but is its contents compressed into a `.zip`.
  - 45MiB size limit
- Standalone DLLs loaded into the game
- - Simply a `.dll` added to the mods folder
  - Only loads a mod assembly into the game

Info for mod-ASSEMBLY (mods with `.dll`s) development:
- Entrypoint
- - You must have a static class with no namespace in your main assembly. This is your entry-point class.
- The entry class must have one of the following names, otherwise it won't be recognised:
- - PatchEntry
    - ModEntry
    - MarseyEntry
- The loader recognises two different optional main entry-point methods on the entry class:
- - 1. Static method named `Entry` that takes a parameter of type `Dictionary<string, Assembly>`; this dictionary will be populated with every loaded game-assembly known by the launcher thus far, with the string being the assembly's name. This will normally include:
    - - - Content.Client
        - Content.Shared
        - Robust.Client
        - Robust.Shared
    - 2. Static method named `Entry` that takes a parameter of type `string`; this is the disk-path where data for mods will be stored. If you want to use this, you should ensure that a folder for your mod data exists.
    - 3. Static method named `Entry` that has the parameters of the above two combined, with the first parameter being the assembly-dictionary and second being the path-string.
    - 4. Static method named `Entry` that takes no parameters
- The loader recognises one more optional method, that being a static method named `AfterEntitySystemsLoaded` on the entry class that takes no parameters. This method is called immediately after every one of the game's `EntitySystem`s have finished loading. This is necessary as you can't resolve any entity systems before this point, otherwise an exception is thrown.
- The mod assembly is loaded like any other game assembly.
