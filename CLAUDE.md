# Contributing

Coding conventions for this repo. Written for coding agents first, humans second — precise over chatty,
examples over prose.

**Quick reference:**
- New fork-owned code → `Sanabi.Framework` (or a `Sanabi`-named file/namespace); prefer it over editing an
  upstream file (see §1).
- Two processes: the launcher UI and the game. Sanabi's patching lives in the **game** process and reaches the
  engine only by reflection/Harmony — see §2 before touching the injection path.
- Follow upstream SS14.Launcher conventions, plus the local C# rules in §3.
- New tests → make them go red before you trust them (see §4).
- The `LauncherInfoModel` JSON endpoint the launcher fetches on startup is documented in §5 — keep the
  embedded fallback in sync with it.
- Config values are CVars; fork ones go in `SanabiCVars`, and game-process ones must also be added to the
  `SanabiConfig` IPC struct (see §6).
- User-facing strings are Fluent `.ftl` files; keep **both** `en-US` and `ru` in sync — those are the only
  locales the fork maintains (see §7).

## 1. Project lineage

SanabiLauncher is a fork of the Space Station 14 launcher:

- [space-wizards/SS14.Launcher](https://github.com/space-wizards/SS14.Launcher) — upstream, vanilla launcher.
  Configured as the `upstream` git remote.
- **SanabiLauncher** — this repo, the modded downstream.

We merge from upstream periodically. PRs mix upstream ports with Sanabi-specific work.

### Where fork code lives

- **Upstream projects** — `SS14.Launcher/`, `SS14.Common/`, `SS14.Loader/`, `Robust.LoaderApi/`,
  `SS14.Launcher.Bootstrap/` and friends hold code that originates upstream.
- **Fork-owned code** — new Sanabi subsystems live in `Sanabi.Framework/` (the mod/patch framework). A file or
  type that is ours is identified by living there, or by a `Sanabi` prefix in its filename, namespace or type
  name.

Prefer adding a new, fork-owned file over editing an upstream one. An upstream file edited in place is a merge
conflict waiting for the next pull; a new `Sanabi.Framework` file merges cleanly. Edit upstream in place only
when you're genuinely changing upstream behaviour (e.g. `SS14.Launcher/HappyEyeballsHttp.cs`).

## 2. Runtime architecture: how patching reaches the game

There are **two processes**, and it matters constantly which one you're in:

- **The launcher UI process** (`SS14.Launcher`, an Avalonia app). Logs in, browses/downloads engine + content,
  then spawns the game. Right before spawning it stands up the Sanabi IPC servers in
  [`SS14.Launcher/Models/Connector.cs`](SS14.Launcher/Models/Connector.cs): a config pipe that hands the game its
  `SanabiConfig` as JSON (built from the user's CVars), a string pipe that receives crash reports back, and a
  per-launch *lifeline* pipe the game holds open for its whole life. The lifeline is how the launcher knows the game
  died on a macOS release, where the process it started is `open`, not the game. This process is **not** patched and
  never loads `Sanabi.Framework` into itself.
- **The game process** (`SS14.Loader` → the engine). This is where Sanabi lives, and the only place assembly
  hiding / detection vectors matter — because this is where the engine (and anything it hosts) can enumerate
  the loaded assemblies and notice the fork.

**Game-process startup** ([`SS14.Loader/Program.cs`](SS14.Loader/Program.cs)):
1. Verify the engine zip's Ed25519 signature, then register an `AssemblyLoadContext.Default.Resolving` hook
   that streams the engine DLLs (`Robust.Client`, `Robust.Shared`, …) straight out of the zip.
2. Reflectively invoke `Sanabi.Framework.Bootstrap.SanabiLoaderEntry.InstallEngineHooks(...)` **by name** — so
   `SS14.Loader.dll` keeps no compile-time reference to the fork and no `AssemblyRef` that would betray it (this
   is why the loader looks vanilla; see §1). This reflection call is the one and only bridge from the
   vanilla-looking loader into Sanabi.
3. Hand control to the engine's own `ILoaderEntryPoint.Main`.

[`SanabiLoaderEntry.InstallEngineHooks`](Sanabi.Framework/Bootstrap/SanabiLoaderEntry.cs) is the fork's real
entry point. It receives `SanabiConfig` over the pipe, and when the config's `PatchRunLevel` includes `Engine`:
initializes Harmony, hides the fork assemblies + patches the detection vectors, runs the engine-level patch
entries, and wires `AssemblyManager`. Content-level patch entries fire later — once content assemblies are
loaded — via `AssemblyManager.OnAssembliesFulfilled`.

**`0Harmony` must never be loaded into the game process unless patching is actually enabled.** RobustToolbox
297.0.5+ added a static constructor to `Robust.Client.GameController` that scans `AppDomain.GetAssemblies()`
for one literally named `0Harmony` and deliberately corrupts its own stack if it finds one — crashing the whole
process with `STATUS_STACK_BUFFER_OVERRUN`/`AccessViolationException` and no usable managed stack trace, the
instant `GameController`'s static members are first touched (which happens unconditionally, every launch).
`SS14.Loader/Program.cs` therefore resolves the embedded `0Harmony` dependency lazily, on an
`AssemblyLoadContext.Default.Resolving` handler, instead of loading it up front — so a patching-disabled run
never loads it at all. Loading it on demand like that isn't enough by itself: a fully-optimized (non-tiered)
JIT can inline a small callee that references a Harmony type straight into its caller and resolve that
reference while compiling the caller, even on a code path that's never executed. That's why the patching-enabled
branch's body lives in its own `InstallPatches` method marked `[MethodImpl(MethodImplOptions.NoInlining)]` — its
compilation, and so any Harmony reference inside it, only happens when it's actually called. When patching *is*
enabled and Harmony does load, `HarmonyManager.Initialise()` and `AssemblyHidingManager`'s hiding calls run as
the very first, back-to-back statements in that method, so there's no gap where it's loaded but not yet hidden.
Keep any new code that touches a Harmony/patch type inside that same `NoInlining`-guarded method (or another one
also marked `NoInlining`) rather than adding it directly to `InstallEngineHooks` or to code that can run outside
the `PatchRunLevel.Engine` gate.

**The engine (RobustToolbox) is not vendored in this repo.** Everything Sanabi does to it crosses a
reflection/Harmony boundary: resolve engine types and methods by qualified name through
`ReflectionManager.GetTypeByQualifiedName` / `PatchHelpers` / `AccessTools`. Never add a compile-time dependency
on the engine.

### The managers (`Sanabi.Framework/Game/Managers`)

- **`HarmonyManager`** — owns the single Harmony instance (`HarmonyManager.Harmony`); `Initialise()` once. See
  the "`0Harmony` must never be loaded..." note above before calling anything Harmony-typed from new code that
  can run with patching disabled.
- **`AssemblyHidingManager`** — the stealth core. `HideBasicAssemblies()` seeds the hidden set
  (`Sanabi.Framework`, `0Harmony`, `SS14.Common`, `MonoMod`, the dynamic-method assemblies);
  `PatchDetectionVectors()` Harmony-patches the runtime enumeration surface (`AppDomain.GetAssemblies`,
  `AssemblyLoadContext`, `Assembly.GetTypes`/`GetType`/`Location`, `Type.Assembly`, stack traces) plus the
  engine's own `ReflectionManager.Assemblies`/`FindAllTypes`. `HideAssembly(...)` adds more at runtime (mods are
  hidden as they load). `ForceEngineView()` is a scoped escape hatch that temporarily *unfilters* those hooks so
  Sanabi's own code can see the real list (used during mod type-discovery); `EngineOverridenCallsites` is an
  allowlist of engine methods that must always see the true, unfiltered list.
- **`AssemblyManager`** — the dictionary of known assemblies (`Robust.Client`/`Robust.Shared` + content) and the
  run-level fulfillment events that gate `PatchRunLevel.Content`.
- **`AssemblyLoadingManager`** — loads external user mods from `LauncherPaths.SanabiModsPath` (`.dll`, folder, or
  `.zip`), gated on the `LoadExternalMods` CVar. It is deliberately **detached** from the engine `ModLoader`
  (see that file's own docs): it registers a mod's types with the engine `ReflectionManager` and drives the
  `GameShared` lifecycle itself, so mods never enter `BaseModLoader.LoadedModules`.
- **`IpcManager`** — the named-pipe client side of the launcher↔game IPC (`SanabiIpcName` for config,
  `SanabiCrashIpcName` for crash reports).

### Proxy profiles

The Proxy tab's profiles (`Sanabi.Framework/Proxy/`, managed launcher-side by
[`SanabiProxyManager`](SS14.Launcher/Models/SanabiProxy/SanabiProxyManager.cs)) route traffic **fail-closed**: while
the selected profile is in use, nothing connects until its proxies pass a probe, and nothing connects while it fails.
Never add a code path that falls back to a direct connection when a proxy is down.
- **Launcher HTTP** — the shared `HttpClient` (built by `SanabiProxyHttp.CreateHttpClient`) asks the manager for a
  route (proxy and fingerprint) on every request (`GetRouteAsync`), and its guard handler throws
  `SanabiProxyBlockedException` while the profile is down. The probe talks to the proxy alone and never names a target to
  it, least of all an SS14 host; wrong credentials of non-SOCKS5 proxies therefore only show up in the first request. A 407 to that request's `CONNECT` then fails the profile until "Check now" or an edit. Any new launcher network path must go through that
  client. Server pings (ICMP/any pre-connect probe) are **permanently disabled** — not a toggle — because launcher-originated probes to game servers are a detection vector; the display-only host DNS lookup is skipped entirely while a proxy is active (`LazySanabiConfig.ProxyActive`). Never create a standalone `HttpClient`/socket for launcher traffic (the old HTTP self-test did, bypassing the proxy gate and identity headers), and never resolve target hostnames locally when a proxy is active (.NET would do so for plain `SOCKS4`, so launcher HTTP refuses that protocol). The selected account is restored before the UI starts any traffic so its proxy/fingerprint apply to the first request, and IPC pipes are `CurrentUserOnly`.
- **Proxy and fingerprint in use** are published as one object (`SanabiProxyManager.IdentityInUse`), so a request during an
  account switch can't mix two accounts. Never read them separately for a request.
- **Requests of one account** — a request carrying a stored account's token, password or email must be marked with
  `SanabiAccountRequest.ForAccount(userId)`; `AuthApi` does it. It then uses that account's own profile and fingerprint,
  whichever account is active, and is blocked if that profile fails its check. A login by name sets `StoredAccountId`
  (`LoginManager.FindStoredAccount`) for the same reason. No global state changes, so parallel
  requests and leaving the login screen are safe. The account's CVars must be loaded (`EnsureAuthServersLoaded`),
  otherwise the request is refused. The guard keeps separate connections per proxy, proxy login and fingerprint, as .NET
  pools by proxy address only.
- **Game UDP** — Lidgren sends via raw `sendto`/`recvfrom` P/Invoke, which Harmony can't intercept. So `Connector`
  starts a `SanabiSocks5UdpRelay` (SOCKS5 UDP ASSOCIATE) in the launcher process and gives the game the relay's
  loopback address as `--connect-address`; the game never learns the real server address.
- **Game HTTP** — `SanabiConfig.GameProxy` → `SanabiGameProxy.Apply` sets `HttpClient.DefaultProxy` in the game
  process before the engine starts (the engine's `HttpClientHolder` leaves `Proxy` unset, so it inherits this).

### Game sandbox (Linux)

With `SanabiCVars.SandboxGame` on (off by default), the game runs in a bubblewrap sandbox, because servers have repeatedly
found ways out of the engine's own one. What it protects is the user's computer: files, other programs, local network. The
code is in `SS14.Launcher/Models/SanabiSandbox/`, launcher process only.
- **Fail closed**: whatever can't be set up throws `SanabiSandboxException` and the game doesn't start. Never fall back to
  starting it without the sandbox. The settings show the same checks (`SanabiSandboxCheck`) when the option is turned on, with
  a command that fixes the problem where there is one.
- **Everything is denied unless listed.** If the game needs another file, add that one in `SanabiGameSandbox.AddMounts`, not
  its folder. Writable mounts are for data only: never something that is run or loaded without the sandbox, like mods. The game
  can swap what is in there at any time, so never check a path in it and then use it, and never open one with
  `UseShellExecute`: .NET runs the file if it's a program. Making symbolic links only
  pretends to work there, as other programs would follow them.
- **Processes**: launcher → its own executable as `SanabiSandboxHost` → `bwrap` → `Sanabi.SandboxStart`, which becomes the
  loader. That program opens two sockets in the sandbox's empty network, passes them out to the host and replaces itself, so
  nothing of the launcher runs next to the game. It's embedded in the launcher, and its files are deleted before the game
  starts. Only ever one sandbox: Ubuntu's AppArmor rules don't let what bubblewrap starts create another.
- **Nothing is inherited**: the host drops every open file it got from the launcher, which may have them from whatever started
  it. The game would keep them, whatever the sandbox hides. Only `OpenInheritable` files are passed on, to bubblewrap.
- **Network**: the host forwards the game's loopback traffic over Unix sockets to `SanabiSandboxNetwork` in
  the launcher, which only lets it reach the game server and the auth server, through the game proxy if there is one. A
  server must not be able to name an address on the local network, this computer's public ones included. No launcher means no network, so the game ends with it:
  closing the window only hides it while a sandboxed game runs (`MainWindow.Sanabi.cs`).
- **Never X11 itself**: it lets every program type into the others and record the screen, and can't be made safe. On Wayland
  the game gets a security context (`SanabiWaylandContext`), as desktops let normal clients do the same things. On X11 it
  gets its own Wayland display, `cage` in a window (`SanabiNestedDisplay`). Cage doesn't know X11's keyboard layouts, so
  they are passed on.
- **Sound goes through a filter** (`SanabiSandboxAudio`, in the host), as the sound server also lets clients record and load
  modules. It passes on a list of commands and refuses the rest. It answers itself what the server and its devices are, because
  OpenAL needs that but the real answers have names, serial numbers and Bluetooth addresses in them. For the same reason it
  replaces all names in what the server says. Without a sound server OpenAL gets its silent device, since the engine crashes without any.
- **Requests** (`SanabiSandboxRequests`): `xdg-open` and the launcher are scripts in the sandbox that write to a pipe. Links
  and the game's own folder open only after the user agreed. Going to another server is done once the game closed, unless
  the account was changed since. Treat every line as an attacker's.
- **Can still leak**: the content database shows what servers the user played on, and a name that a proxy on the local
  network looks up could lead there, and a server could name the router's public address. All are written down where they happen.

`SanabiGameSandboxTest` tries to get out with shell scripts, `SanabiSandboxFilterTest` covers sound and requests,
`SanabiSandboxSeccompTest` the system calls. CI runs them on
Ubuntu, set up like a user would, and in containers of other distributions. Don't loosen anything there to make them pass. The engine
isn't in there, so after changing what the game can see or ask for, also start a real server's content in the sandbox.

### Footprint

For privacy, what SS14 infrastructure can see of the launcher should match the vanilla launcher: the official services
(hub, auth, CDN), other hubs, and game servers, including what the game process exposes to a server. Towards those, no new
requests, hosts, headers, retries, probes, pipe names, environment variables, launch arguments, or files and tables the
game process could read. Fewer requests is fine. When unsure, compare with vanilla and keep its behaviour. Deliberate fork
features, like the retrying downloads below, are exceptions; don't extend them to other traffic.

It doesn't cover hosts that aren't SS14's, like our launcher info and the changelog image: those may be retried.

Use the `footprint` skill ([`.claude/skills/footprint/SKILL.md`](.claude/skills/footprint/SKILL.md)) when changing
anything an SS14 service or server could notice, and to audit existing code.

Anything given up for this gets a comment at the spot starting `Footprint:`, saying what was given up, what vanilla
does and what must not change. Find them with `grep -rn "Footprint:" --include="*.cs" .`. Those spanning several files:
- **No automatic retries** for server status, server info, hub and auth requests. A failure stands until the user acts.
  Asking the official hub, auth and `info.json` fallback hosts through `UrlFallbackSet` isn't a retry: vanilla does it too.
- **Expanded server entries reuse fetched details until refresh.** Scrolling or filtering one back into view doesn't
  fetch them again.

### Downloads

Everything big goes through `SS14.Launcher/Models/SanabiDownload/`, launcher process only. Never `await` a response body
directly: `HttpClient` has no timeout once the headers are in, so a dropped VPN hangs it forever.
- **`SanabiDownloadSession`** — one per update. `RetryAsync` retries with backoff and gives up only after a while without
  progress; its `SanabiDownloadAttempt` has `SendAsync`/`OpenBodyAsync`, which time out when the network goes quiet.
  Report progress through the attempt, not the session: only an operation's own progress may reset its failure count.
  Local disk errors must not surface as `IOException` in there, that counts as network trouble (`SanabiDiskException`).
- **`SanabiFileDownloader`** — engines, modules and content zips: parallel HTTP ranges, with a journal next to the partial
  file in `LauncherPaths.SanabiDownloadsPath` so it resumes after a restart. `singleRequest` is for game servers, see below.
- **`Updater.SanabiDownload.cs`** — manifest-based content. `SanabiPrefetchContentAsync` downloads blobs in parallel and
  commits them about every second *before* the upstream transaction that installs the version, which then finds nothing
  missing. `BatchQueue` spreads files randomly over batches and lets idle connections steal work, as file sizes are unknown
  and very uneven. Indices inside a request are always ascending.
- **Content from a game server looks like vanilla's download** (`SanabiContentSource` decides): one connection, one request
  for all missing files, or one `GET` without `Range` for `client.zip`. After a failure it asks again, one request at a
  time, only for what is still missing.
- **As in vanilla**, `OPTIONS` is sent after reading the manifest and only if files are missing, and there are no conditional
  requests (`If-None-Match`).
- **`SanabiNetworkWatcher`** — hooked into `HappyEyeballsHttp`. Closes connections whose local address disappeared (VPN
  went down), remembers working DNS answers, avoids addresses that connect but never answer.
- **`SanabiDownloadPriority`** — while a download runs with `SanabiCVars.PrioritiseDownloads` on, new background traffic
  should wait for `WaitUntilIdleAsync` (bulky) or `EnterBackgroundRequestAsync` (small and visible in the UI).

Measure changes with `dotnet run -c Release --project SS14.Launcher.DownloadBenchmark -- [ss14:// address] [--runs N]
[--seconds N]`. It downloads a real server the pre-`SanabiDownload` way and the current way, in a temporary data directory.

### Opening fast

Opening the launcher and using it on a slow computer or connection is treated as a feature. What keeps it fast:
- `publish.py` precompiles the launcher (ReadyToRun). **Launcher only**: the loader's files are visible to the game.
  `MSBuild/Sanabi.ReadyToRun.targets` makes that cover generics across assemblies too. The launcher's files only work as a
  set because of it: never replace a single DLL of a release.
- `Program` loads settings and services on another thread while Avalonia connects to the windowing system. Nothing in
  `LoadConfig`/`RegisterServices` may need the UI thread, and the selected account is still restored before any request.
- Startup reads settings with `SanabiSqliteReader`; Dapper generates code at runtime, so call `SanabiDapperSetup.Ensure()`
  where it's first used instead. `content.db` opens in the background: await `ContentManager.EnsureInitializedAsync()`.
- The window never waits for a request. `ServerListCache` shows hubs as they answer, but strictly in priority order.
- UI that is rarely shown goes into a `SanabiDeferred`. The Servers tab only has rows for what's in view, and builds them
  a few at a time (`SanabiServerRows`). Favorites deliberately don't: an open one must keep asking for `/info` after a
  refresh, as in vanilla.
- Emoji and other scripts need a font lookup in the system, slow enough to freeze the list. `SanabiFontFallbackCache` remembers
  them, and `ServerListCache` has it look up the server names in the background before they are shown. Benchmark lists with
  realistic names: plain English ones hide this.
- Only `App` creates a `MainWindowViewModel`. A second one doubles the requests every favorite gets.

### The patch-entry model

Fork features are static methods tagged `[PatchEntry(PatchRunLevel.Engine | Content)]`
([`PatchEntryAttribute.cs`](Sanabi.Framework/Game/Patches/PatchEntryAttribute.cs));
`PatchEntryAttributeManager.ProcessRunLevel(level)` discovers and invokes them at the matching stage. An entry
method takes either no args or a single `Dictionary<string, Assembly?>` (it receives `AssemblyManager.Assemblies`).
`Engine` = engine assemblies loaded but the game entry point not yet started; `Content` = everything loaded and
running. The individual Harmony patches themselves live under `Sanabi.Framework/Game/Patches/`.

## 3. C# code style

Follow upstream Space Wizards' C# conventions
([style guide](https://docs.spacestation14.com/en/general-development/codebase-info/style-guide.html),
[conventions](https://docs.spacestation14.com/en/general-development/codebase-info/conventions.html)), plus the
local rules below.

**Cast explicitly, with the target type in parentheses:**
```csharp
var myFloat = (float)GetMyInt();   // do this
float myFloat = GetMyInt();        // not this
```

**Name every optional argument.** An optional parameter is always passed with its name, so the call site says
what the value *means* instead of making the reader go read the signature. Required parameters stay positional:
```csharp
// do this
AssemblyHidingManager.HideAssembly("Harmony", exact: false);
PatchHelpers.TryPatchMethod(target, postfix, HarmonyPatchType.Postfix);

// not this - what is 'false'?
AssemblyHidingManager.HideAssembly("Harmony", false);
```

**Use verbose names**, even where existing code is archaic:
```csharp
TransformSystem transformSystem;   // not 'xform'
SpriteComponent spriteComponent;   // not 'sprite'
```

**`TryGet`/`Resolve`/`Ensure` naming.** `TryGet...` implies a pure lookup: it either finds the thing or it
doesn't, with no side effects either way. If a "`TryGet`" actually creates the thing when it's missing, name
it `Resolve...` or `Ensure...` instead — whichever reads better — not `TryGet...`:
```csharp
// misleading - this creates the entry as a side effect, which "TryGet" doesn't promise
private bool TryGetTemplate(string id, out Template template)

// do this instead
private bool ResolveTemplate(string id, out Template template)
```

**Compare enums with `==`, not `.Equals`.** An enum's `Equals` is inherited from `System.Enum`, a class, and
takes an `object`, so calling it boxes both sides — two heap allocations for what `==` does as a single
integer compare. It reads identically, compiles clean, returns the right answer, and only shows up as garbage.
It matters most where the comparison runs in bulk (a struct used as a dictionary key, whose `Equals`/
`GetHashCode` run on every lookup).
```csharp
return Flags.Equals(other.Flags);   // not this - two boxes per call
return Flags == other.Flags;        // this - an integer compare, no allocation
```
`==`, `!=` and bitwise tests (`(flags & Flag) != 0`) never box.

## 4. Testing: prove a test can fail

`SanabiTestDataDirectory` points `LauncherPaths` at a temporary directory for the whole test project, so tests can't touch
the data of an installed launcher.

A test you have never watched fail is not yet a test — it might pass no matter what the code does. Before you
trust a new test, make it go red on purpose, then green again.

**The recipe.** With the test passing, sabotage the thing under test — invert the condition, neutralize the
feature, return a wrong value, or comment out the fix — run the test, and confirm it fails *for the expected
reason* (the assertion you care about, not a compile error somewhere else). Then revert and confirm it passes.
A test that stays green both ways asserts nothing; a test that fails for the wrong reason is testing the wrong
thing. Keep these break-it experiments local — they are never committed.

**Automate the red path for on/off features.** When a feature can simply be switched off — assembly hiding is
the obvious one — don't rely on remembering to sabotage it by hand. Add a permanent *negative-control* test
that disables the feature and asserts the symptom comes back, so the red path runs on every CI run alongside
the green one. If the negative control ever passes-by-doing-nothing, the whole suite around that feature is
suspect.

**UI tests** are in `SS14.Launcher.UiTests`, which opens the real window without a display (`SanabiUiTestApp.Start`) and
answers its requests itself. They are apart from `SS14.Launcher.Tests` because some tests there need there to be no
Avalonia application. The benchmark in there only runs when asked for:
```sh
dotnet test SS14.Launcher.UiTests -c Release --filter FullyQualifiedName~SanabiUiBenchmark --logger "console;verbosity=detailed"
```
This machine is probably faster than most users'. To simulate a slow one, build first, then put this in front of the command and
add `--no-build`: `systemd-run --user --scope -p CPUQuota=40% -p CPUQuotaPeriodSec=10ms taskset -c 2,3`. For a slow
network, run in `unshare -Urn` with `tc qdisc add dev lo root netem delay 300ms loss 2% rate 1mbit` and a local server.

**In-repo example.** The stealth harness (`SS14.Launcher.StealthProbe`) runs the game engine's real
assembly-detection vectors against Sanabi and exits non-zero if any of them finds it.
`StealthHarnessTest.HidesSanabiFromAllProbes` is the green path (hiding on → nothing found).
`StealthHarnessTest.DetectsSanabiWhenHidingDisabled` is the negative control: it runs the harness with
`--expect-visible` (hiding off) and asserts the probes *did* find Sanabi — proving they can actually detect a
leak, so a green result in the other test means something. This is also how the harness earned its keep: run
against the live Harmony patches, it surfaced real stealth leaks the logic-only unit tests could not.

## 5. `LauncherInfoModel` JSON format

The launcher fetches a JSON document from `ConfigConstants.UrlLauncherInfo` (see
[`SS14.Launcher/ConfigConstants.cs`](SS14.Launcher/ConfigConstants.cs)) on startup, which is
deserialized into `LauncherInfoManager.LauncherInfoModel`
(see [`SS14.Launcher/Models/LauncherInfoManager.cs`](SS14.Launcher/Models/LauncherInfoManager.cs)).
This controls things like random flavour-text messages shown on the connecting screen, out-of-date
detection, and the changelog shown when the launcher is out of date.

If the endpoint is unreachable or returns invalid data, the launcher falls back to the JSON
embedded in `SanabiGlobal.FallbackLauncherInfoData`
(see [`Sanabi.Framework/Data/SanabiGlobal.cs`](Sanabi.Framework/Data/SanabiGlobal.cs)) — keep that
fallback in sync with whatever shape you add here.

Standard JSON doesn't support comments, so below is an annotated reference showing every field.
A real payload must **not** contain the `//` comments below.

```jsonc
{
  // Per-locale lists of random flavour-text messages shown on the connecting screen
  // (see RandomMessage.xaml.cs / ConnectingOverlay.xaml). Keys are culture names
  // (e.g. "en-US", "ru", "de", matching LocalizationManager.AvailableLanguages).
  // The launcher picks the list matching the currently selected language, walking up
  // parent cultures (e.g. "ru-RU" -> "ru") if there's no exact match, then falling
  // back to "en-US" if that locale has no messages of its own
  // (see LauncherInfoManager.GetMessagesForCurrentCulture). Missing/empty for a given
  // locale (with no "en-US" fallback available either) -> no random message is shown.
  "messages": {
    "en-US": [
      "First random message",
      "Second random message"
    ],
    "ru": [
      "Первое случайное сообщение"
    ]
  },

  // List of launcher version strings (must match ConfigConstants.CurrentLauncherVersion
  // exactly) that are considered up-to-date. If the running launcher's version isn't in
  // this list, the "out of date" overlay is shown (see MainWindowViewModel.OutOfDate).
  "allowedVersions": [
    "SANABI-220-7"
  ],

  // Optional. Ordered list of changelog entries, shown top-to-bottom in a scrollable
  // list inside the "out of date" overlay (see MainWindowContent.xaml), each entry
  // getting its own visual version header. Order them newest-first.
  // Missing/null/malformed -> treated as empty (no changelog shown); entries with a
  // blank/missing "version" or a missing "changes" are silently dropped
  // (see LauncherInfoModel.ChangelogEntries).
  "changelog": [
    {
      // Version header text for this entry. Free-form string (not required to be a
      // real launcher version), shown as-is above the entry's changes.
      "version": "SANABI-220-7",

      // Per-locale changelog body text for this entry, keyed by culture name like
      // "messages" above, and resolved the same way (current language -> parent
      // cultures -> "en-US"; see LauncherInfoManager.GetLocalizedChangelog). Entries
      // with no text for the current language or "en-US" are hidden. Re-resolved when
      // the language is switched. Supports newlines (\n) and is wrapped/displayed
      // as-is; no other formatting (e.g. markdown) is applied.
      "changes": {
        "en-US": "- Added a changelog.\n- Fixed some bugs.",
        "ru": "- Добавлен список изменений.\n- Исправлены ошибки."
      }
    },
    {
      // Legacy format: a plain string is still accepted and treated as "en-US" text
      // (so it's shown for every language that has no text of its own).
      "version": "SANABI-220-6",
      "changes": "- Older entry."
    }
  ],

  // Optional. Absolute URL to an image shown at the bottom of the scrollable
  // changelog container. Empty string (or omitted) -> nothing is shown.
  // The downloaded bytes are sniffed by magic number before being decoded, so
  // only recognized image formats are rendered; anything else (or a failed
  // download) is silently skipped. PNG is the primary/expected format; JPEG,
  // GIF, BMP, and WEBP are also supported on a best-effort basis
  // (see MainWindowViewModel.LoadChangelogMedia / IsSupportedImage).
  // Rendering is done via AnimatedImage.Avalonia's AnimatedSource, so an
  // animated GIF (or animated/static WEBP, PNG, etc.) will actually play,
  // not just show its first frame.
  "changelogMediaUrl": "https://example.com/changelog-media.gif"
}
```

### Notes

- All fields except `messages` and `allowedVersions` are optional and default
  to an empty/blank value when omitted — the launcher must never crash or hard-fail on missing or
  malformed data from this endpoint, only degrade gracefully (skip the affected feature and log a
  warning).
- Cut a release with `python sanabi_release.py [version]` (`--dry-run` to preview): from a clean, up-to-date
  `master` it replaces the version from `Launcher.props` everywhere, commits it, and pushes `master` and the
  `v<version>` tag together, which starts the Publish Release workflow. It only warns about `allowedVersions`, so
  add the new value to the launcher info JSON yourself (`/var/www/sanabi/launcher-info.json` on the `game.klovnstation.org` server), otherwise that release is shown as out-of-date.

## 6. CVars (configuration values)

Every persisted setting is a **CVar**: a typed, named, defaulted value defined with
`CVarDef.Create("Name", defaultValue)` ([`SS14.Common/Data/CVarDef.cs`](SS14.Common/Data/CVarDef.cs)).

**Where they live.**
- Upstream CVars → [`SS14.Launcher/Models/Data/CVars.cs`](SS14.Launcher/Models/Data/CVars.cs).
- Fork CVars → the `SanabiCVars` partial class in `Sanabi.Framework/Data/SanabiCVars*.cs`, split across partial
  files by topic (e.g. [`SanabiCVars.cs`](Sanabi.Framework/Data/SanabiCVars.cs) for general stealth/UI toggles,
  [`SanabiCVars.Patching.cs`](Sanabi.Framework/Data/SanabiCVars.Patching.cs) for patch toggles).
- Account-scoped CVars → `SanabiAccountCVars` ([`SanabiAccountCVars.cs`](Sanabi.Framework/Data/SanabiAccountCVars.cs)):
  one value *per account* (e.g. the HWID `SpoofingSeed`), stored under the key `"<guid>::ACCOUNT::<name>"`.

**Registration is reflection-based — just declaring the field is enough.** `DataManager.InitializeCVars()`
([`SS14.Launcher/Models/Data/DataManager.cs`](SS14.Launcher/Models/Data/DataManager.cs)) walks the public static
fields of `CVars` and `SanabiCVars` and registers every `CVarDef` it finds; account CVars are registered per
account via `AssignAccountCVars(guids, typeof(SanabiAccountCVars))`. So a new fork setting is just a new
`public static readonly CVarDef<T>` field in the right class — no extra wiring. Values persist in the launcher's
SQLite config DB. Read/write with `GetCVar` / `SetCVar` (`GetActiveAccountCVarOrDefault` for account CVars); UI
view-models commit through `SetAndCommitCvar`. Default to the safe/off value (patching defaults to off).

**CVars are launcher-UI-process state; the game process never reads them directly.** The settings the game needs
are copied into the `SanabiConfig` object and sent over IPC as JSON
([`SanabiConfig.cs`](Sanabi.Framework/Data/SanabiConfig.cs); the IPC transport is
`IpcManager.RunObjectPipeServer`/`RunObjectPipeClient`, see §2). `SanabiConfig` is a plain class serialized with
**source-generated** `System.Text.Json` (`SanabiJsonContext`) — source gen, not reflection, because the game
process publishes trimmed (`RobustILLink`) and the reflection serializer would be stripped. It can therefore
carry strings and lists, not just blittable primitives. To expose a CVar *to the game*, do all three:
1. declare the `CVarDef` in `SanabiCVars`;
2. add a matching property to the `SanabiConfig` class (strings / `List<string>` / nested objects are fine; if
   you add a brand-new top-level payload type, give it a `[JsonSerializable(...)]` entry on `SanabiJsonContext`);
3. map CVar → property in `SanabiConfigExtensions.Configure(dataManager)`.

A CVar that only affects the launcher UI (e.g. `StartOnLoginMenu`, `FancyBackground`) needs only step 1. Note the
config DB only persists primitive-typed CVars (string/bool/int/long), so a list-valued setting is stored as a
JSON `string` CVar and parsed on both ends — see `EnabledExternalMods` / `EnabledExternalModsCVar`.

**Saving.** Setting a value updates memory and queues the database write; `CommitConfig` hands the queue to
[`SanabiConfigWriter`](SS14.Launcher/Models/Data/SanabiConfigWriter.cs), the one background writer, which writes each
batch in a transaction, strictly in order. A failed batch stays at the front and is retried on the next commit; one that
keeps failing is written command by command, dropping only commands that can never succeed. `DataManager.Close` commits
and blocks until everything is written, or it gives up and logs what was lost. Queue new writes with
`DataManager.AddDbCommand`, never on a connection of your own.

### Per-account CVars

Some settings need a *separate value per logged-in account* rather than one global value — these live in
[`SanabiAccountCVars`](Sanabi.Framework/Data/SanabiAccountCVars.cs). They are defined exactly like any other
CVar (`CVarDef.Create(...)`), but each account gets its own stored entry, keyed
`"<account-guid>::ACCOUNT::<name>"` (`DataManager.GetAccountCVarIdentifier`).

Current members:
- **`SpoofingSeed`** (`long`, a bit-reinterpreted `ulong`) — the seed the HWID spoofer
  ([`HwidPatch`](Sanabi.Framework/Game/Patches/HwidPatch.cs)) and the spoofed fingerprint derive from. Per-account
  so each account presents its own stable-but-distinct HWID.
- **`ShouldRegenerateSeed`** (`bool`) — when set, a fresh `SpoofingSeed` is generated the next time the account's settings
  are loaded (when it becomes active, or before the first request of its own), then cleared.
- **`AuthServers`** (`string`) — the account's auth-server URL set (vertical-bar-separated sets, comma-separated
  fallbacks); a sentinel default (`AuthServersDefaultSerializedNullEscapeValue`) means "unset, use the default".
- **`ProxyProfile`** (`string`) — id of the proxy profile the account uses; empty (or a deleted id) means none. The
  profiles themselves are global (`SanabiCVars.ProxyProfiles`); see "Proxy profiles" in §2.

**Lifecycle.** Unlike global CVars (registered once in `InitializeCVars`), per-account entries are materialized
lazily by `AssignAccountCVars([userId], typeof(SanabiAccountCVars), overwrite: false)`: from
`DataManager.BeforeActiveAccountUpdate` when an account becomes active, and from `LoginManager` where it needs the
values of an account that may not have been active. Every such call creates the missing entries and loads the saved
values from disk, leaving alone any whose write is still pending.

**Access** ([`DataManager.cs`](SS14.Launcher/Models/Data/DataManager.cs)):
- `GetActiveAccountCVarOrDefault(def)` — the active account's value, or the CVar default if there's no active
  account or no stored entry. This is what `SanabiConfig.Configure` uses (e.g. for `SpoofingSeed`).
- `GetAccountCVar(def, guid)` / `GetAccountCVarOrDefault(def, guid?)` — a specific account's value.
- `SetAccountCVar(def, guid, value)` / `TrySetActiveAccountCVar(def, value)` — write (persisted to SQLite under
  the account-scoped key).

**Adding a per-account CVar:** declare the field in `SanabiAccountCVars` — it is assigned automatically for each
account as it activates (no `InitializeCVars` change needed, since that only registers the global `CVars` and
`SanabiCVars`). If the game process needs it per-account, read it via `GetActiveAccountCVarOrDefault` inside
`SanabiConfig.Configure` and carry it in the `SanabiConfig` struct, exactly as `SpoofingSeed` does.

## 7. Localization

User-facing strings are [Fluent](https://projectfluent.org/) `.ftl` files under
`SS14.Launcher/Assets/Locale/<culture>/`, embedded as Avalonia resources (`avares://`) and loaded by
[`LocalizationManager`](SS14.Launcher/Localization/LocalizationManager.cs) via the Linguini library. Localization
is a **launcher-UI-process** concern only — the game process has nothing to do with it.

**How a culture is assembled.** `LoadCulture(culture)` builds a fresh Fluent bundle by first loading the
`en-US` files as the base layer, then layering the selected culture's files on top with
`AddResourceOverriding` (walking up parent cultures, e.g. `ru-RU` → `ru`). So **`en-US` is always the fallback**:
any key missing in the active locale falls back to the `en-US` text, and a key missing everywhere makes
`GetString` return the key string itself. The active culture is chosen at startup from the `CVars.Language`
CVar, or the matched system culture if unset; `SwitchToLanguage` rebuilds the bundle and fires `LanguageSwitched`
so views re-resolve their strings. `AvailableLanguages` is the language-picker list.

**Two `.ftl` files per maintained locale:**
- `text.ftl` — upstream strings (synced from Weblate; don't hand-edit for fork features).
- `sanabi.ftl` — **fork-added strings go here.**

**Always keep `en-US` and `ru` in sync — they are the only locales the fork maintains.** Both carry a
`sanabi.ftl`; every other culture directory has only the upstream `text.ftl` (and mostly from Weblate), so fork
strings simply don't exist there and fall back to `en-US`. When you add or rename a user-facing string:
1. add the key to **both** `Assets/Locale/en-US/sanabi.ftl` and `Assets/Locale/ru/sanabi.ftl`;
2. don't bother with the other locales — leave them to fall back. Adding a half-translated key to only one of
   `en-US`/`ru` is the bug to avoid.

(Weblate stores sub-tag codes with an underscore — `zh_Hans`, `pt_BR` — which `LocalizationManager` maps back to
the hyphenated culture name; keep fork locale folders named to match what the loader expects.)
