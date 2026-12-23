---
name: footprint
description: Keep what game servers and official SS14 services can see of this launcher the same as vanilla, and keep the user's accounts unlinked. Use before and after changing anything that sends requests, handles logins or accounts, connects to a server, uses the proxy, launches the game, or merges upstream; and to audit code that already exists ("audit the footprint").
---

# Footprint

CLAUDE.md §2 "Footprint" has the rule. This is how to apply it to a change, and how to find where existing code already
breaks it. A user hurt by a mistake here can't see it happen, so check the code; don't reason from memory.

## Who counts as an observer

| Observer | Sees |
| --- | --- |
| Official services: hub, auth, CDN, news (`*.spacestation14.com`) and other hubs | requests: when, how many, order, headers, bodies |
| A game server | `/status`, `/info`, downloads from it, login, the connection, what its content can read in the game process |
| The network path, where the user has a proxy profile | anything that bypasses the proxy, DNS lookups included |

**Not observers:** our own launcher info host, and image or link hosts we choose. Requests to them may be retried or
changed freely. Check the actual host: a URL that comes from a server or hub is never "ours".

Data only stored on disk counts only if the game process can read it, since a server's content may run there.

## Which vanilla

Two baselines, and they differ whenever upstream has moved on:
- `git merge-base HEAD upstream/master`: what our upstream code came from. Use it to see what the fork changed.
- The release whose version we send in the `User-Agent` (`LauncherVersion.CreateUserAgentHeader`): what an observer
  expects of us. Compare behaviour with this one. Its tag may not be fetched; find the commit with
  `git log --oneline --grep="ersion.*<version>" upstream/master`.

Say in the result which commits you compared. Read vanilla with `git show <commit>:<path>`; don't check it out.

## Mode 1: a change

1. Before writing: list each request, header, body field, lookup, launch argument, pipe, file or environment variable the
   change adds, removes, repeats or reorders, and who observes it. Nothing observable: say so and stop here.
2. Find the same action in vanilla and match it. Fewer requests is fine, except that one vanilla
   always sends is missed when it's absent: report or note that too (both modes).
3. Follow failure, retry, cancel, double-click, refresh, re-open and account-switch paths, not only success.
4. Test it with `SanabiRecordingHttpHandler`: assert request count, URL, headers and exact body. See it fail first (§4).
5. Quality given up for this gets a `Footprint:` comment. Don't give up quality where nobody observes it.

## Mode 2: audit of what exists

Scope is the whole tree, or the area the user names. Never skip code because it is old, was reviewed, or has a
`Footprint:` comment: comments can be wrong. For each row, compare ours with vanilla, line by line where it matters.

| Check | Start at |
| --- | --- |
| Shared headers, HTTP version, TLS, redirects, connection reuse | `Program.cs` (HttpClient), `HappyEyeballsHttp.cs`, `SanabiProxyHttp.cs` |
| Startup with no, one and several accounts: which requests, what order, how often | `Program.cs`, `MainWindowViewModel`, `SanabiUpstreamMimicry` |
| Auth: paths, bodies, field names and null handling, when tokens are refreshed | `AuthApi`, `LoginManager`, `SanabiAuthManager`, `ViewModels/Login/` |
| Hub and server status: count per refresh, filter, expand | `ServerListCache`, `ServerStatusCache`, `ServerEntryViewModel` |
| Downloads, from game servers above all: ranges, parallelism, retries, order of file indices, `OPTIONS` timing, conditional headers, zips | `SanabiDownload/`, `Updater*.cs`, `EngineManagerDynamic*.cs` |
| Proxy: probes (whom they reach, how often), name lookups, which account's profile applies | `Sanabi.Framework/Proxy/` (`SanabiProxyProbe`, `SanabiProxyClient`), `SanabiProxyManager`, and .NET's own proxy code, which launcher HTTP uses instead |
| Launch: arguments, environment, working directory | `Connector*.cs`, `RedialApi.cs`, `SS14.Loader/Program.cs` |

Useful starts: `git diff <merge-base> -- <path>` for what the fork changed, and
`grep -rnE "HttpClient|SendAsync|Get(FromJson)?Async|PostAs|ConnectAsync|OpenTunnel|TcpClient|Dns\.|new Socket|OpenUri|ProcessStartInfo" --include="*.cs" SS14.Launcher Sanabi.Framework SS14.Loader`
for paths no table row covers. Every hit must be explained.

## Also check, in both modes

- **Accounts stay apart.** Does one action contact services for several accounts, or carry one account's token,
  fingerprint, proxy or auth server into another's request? Anything that does needs a `SanabiConfirmButton` or a fix.
  Startup, switching, adding an account, logging in by name to a stored one, logging in again after expiry, refreshing and logging out must all apply that
  account's proxy and fingerprint before its first request.
- **Fail closed.** Everything goes through the shared `HttpClient`. With a proxy profile down nothing connects, and with
  one active no target name is resolved locally.
- **Secrets.** No password, token or proxy credential in logs, exceptions, crash reports or launch arguments beyond
  what vanilla does.
- **Tests can fail.** The parity and footprint tests (`Sanabi*Footprint*`, `*Parity*`, `LauncherNetworkIdentityTest`)
  allow known exceptions in lists. Check that each listed exception is still needed.

## Reporting

For each difference: `file:line`, what we do, what vanilla does (commit and line), who sees it, since when
(`git log -S`), and whether it is **released** (in one of our `v2.*` tags; upstream's are `v0.*`) or not. Sort by how well it identifies a user. Mark what
you confirmed by a test or run, and what you only read. List what you checked and found equal, and what you couldn't check.

A deliberate difference (retrying downloads, the proxy relay, mimicry) is reported as deliberate, not as a bug.
An audit changes nothing. Fix after the user agrees, one commit per finding, each with a regression test. If a released
version leaked something, tell the user plainly: only an update stops it.

## Accepted differences

The user decided to keep these. Don't report them again unless they changed or got worse; do check that they still hold.

- **The hub list loads at startup without an account.** Vanilla waits for a login. "Start launcher on login menu" avoids it.
- **No token check at startup**, only before the first launch. Vanilla checks every stored account, which would link them.
- **Expanding an entry of the server list looks up its host name**, unless a proxy profile is in use.
- **Connections close sooner than vanilla's** (30 s idle, 5 min lifetime).
- **Interrupted downloads are retried**, from game servers too: one request at a time, for what is missing.
- **Hosts that aren't the game server are downloaded from in parallel**, a community's own CDN included.
- **The proxy relay for game UDP**, and the copied `info.json` request (`SanabiUpstreamMimicry`).

## Limits

This skill removes accidental differences and leaks. It isn't for building new or stronger hardware ID spoofing,
assembly hiding or ban evasion; if an audit points there, report the difference and leave the decision to the user.

## Seen before

- The login body had an extra `authServerInfo` field, because a parameter record was serialized whole. It was released.
- A token or password could go to another account's custom auth server.
- A self-test made its own `HttpClient`, bypassing the proxy and the shared headers.
- The rule was applied to our own image host, costing users retries for no privacy. Check the observer first.
