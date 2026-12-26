
account-drop-down-switch-no-account = Switch to no account
account-drop-down-refresh-tokens = Refresh all account tokens
account-drop-down-busy-refreshing-tokens = Refreshing all tokens...
account-drop-down-confirm-refresh-tokens = Confirm: refresh all account tokens
account-drop-down-confirm-switch = Confirm: switch to { $name }
account-drop-down-refresh-tokens-off-tooltip = Turned off. You can turn it on in the Sanabi tab.

add-favorite-window-button-add = Add
# 'Example' address shown as a watermark in the address input box
add-favorite-window-example-address = ss14://example.com

connecting-ok = Ok
connecting-status-client-launch-failed = The launcher couldn't start the game ({ $reason }). Open the crash report for details, or run a test launch to find out why.
connecting-status-client-exited-during-startup = The game closed while it was starting ({ $reason }). Open the crash report for details, or run a test launch to find out why.
connecting-status-client-never-started = The game was launched, but it never started. Run a test launch to find out why.
connecting-status-client-crashed-running = The game crashed ({ $reason }). Open the crash report for details.
connecting-status-client-reason-unknown = no exit code

## Strings for the "crash report" dialog window, shown when the game client crashes

crash-report-window-title = Game Crashed
crash-report-heading = The game has crashed
crash-report-description = Something went wrong and the game had to close. The details below may help figure out what happened - copy them if you're asking for help.
crash-report-button-copy = Copy to Clipboard
crash-report-button-close = Close
crash-report-button-open-report = Crash Report
crash-report-button-open-logs = Open Logs
crash-report-button-test-launch = Run Test Launch
crash-report-button-test-launch-tooltip = Checks your install, then starts the game offline with full logging. It doesn't log in or join a server. A game window may appear for up to 30 seconds.

crash-report-test-stage-checks = Checking your install…
crash-report-test-stage-launch = Starting the game with full logging. A window may appear for up to 30 seconds…
crash-report-test-stage-launch-without-patches = That failed. Trying again with patching off…
crash-report-test-saved = Report saved to: { $path }
crash-report-test-verdict-passed = Test launch passed: the game ran normally. If it still fails on a server, the problem is probably specific to that server or your connection.
crash-report-test-verdict-open-broken = The game runs when started directly, but macOS refuses to start it the normal way. The launcher will start it directly instead, so try connecting again. The game may show a different name and icon in the Dock.
crash-report-test-verdict-patches-broken = The game only runs with patching off. Turn off patching, or the patch or mod you enabled most recently.
crash-report-test-verdict-game-broken = The game failed however it was started. Copy this report when asking for help.
crash-report-test-verdict-proxy-blocked = Your proxy profile isn't working, so nothing may connect. Fix or change the profile and try again.
crash-report-test-verdict-nothing-to-test = The launch didn't get far enough to test. The install checks are below.

# 'Example' address shown as a watermark in the address input box
direct-connect-address-example = ss14://example.com:1212

hub-settings-button-save = Save

hub-settings-button-help = ?
hub-settings-checkbox-enable-default = Enable default hub(s)
hub-settings-heading-community = Community hubs
hub-settings-checkbox-enable-community = Enable community hubs (the vanilla launcher never contacts these)
# 'Example' address shown as a watermark in the custom hub address input box
hub-settings-address-example = https://example.com/hub/

## Strings for the "register" view on login

login-register-title = Register
login-register-username-watermark = Username
login-register-email-watermark = Email Address
login-register-password-watermark = Password
login-register-confirm-password-watermark = Confirm Password
login-register-age-checkbox = I am 13 years of age or older
login-register-button-submit = Register
login-register-button-switch-to-login = Log into an existing account instead
login-register-error-username-empty = Username is empty
login-register-error-username-too-long = Username is too long
login-register-error-username-too-short = Username is too short
login-register-error-username-invalid-char = Username contains an invalid character
login-register-error-unknown = ???
login-register-error-email-empty = Email is empty
login-register-error-email-invalid = Email is invalid
login-register-error-password-empty = Password is empty
login-register-error-password-mismatch = Confirm password does not match
login-register-error-age = You must be 13 or older
login-register-busy-registering = Registering account...
login-register-error-title = Unable to register
login-register-busy-logging-in = Logging in...

## Strings for the "resend confirmation email" view on login

login-resend-title = Resend email confirmation
login-resend-message = If you've managed to... misplace your original confirmation email, you can send another one here by entering your email address.
login-resend-email-watermark = Your email address
login-resend-button-submit = Submit
login-resend-button-back = Back to login
login-resend-busy = Resending email...
login-resend-success-title = Confirmation email sent
login-resend-success-message = A confirmation email has been sent to your email address.
login-resend-error-title = Error

main-window-out-of-date-warning-desc = A new version of the launcher exists and this message is only here because it's probably worth downloading! You may either download the new version at the given link or dismiss this warning.
main-window-out-of-date-dismiss = Fuck off

main-window-login-proceed-logged-out = Proceed logged-out and query hub

tab-servers-no-hubs-title = You have no hub APIs set!
tab-servers-no-hubs-desc =
    You have no hub APIs specified in your settings to use, or none of them work. This means no servers will show up here. This can be changed in your settings.
    Also this UI looks pretty terrible so please remind me to change it.

server-entry-dns-error = DNS-ERR

tab-home-file-picker-title = Select replay or content bundle file
tab-home-file-picker-filter-replay-or-bundle = Replay or content bundle files

tab-options-clear-content-done = Server content cleared.
tab-options-clear-content-blocked = Close the game and any connection first.
tab-options-clear-content-failed = Clearing failed, see the launcher log.
tab-options-show-changelog = Show changelog
tab-options-show-changelog-desc = Shows the changelog overlay on the home page, as if the launcher were out of date.

## Strings for the "Sanabi" tab

tab-sanabi-title = Sanabi
tab-sanabi-heading-patching = Patching
tab-sanabi-enable-patching = Enable patching
tab-sanabi-enable-patching-desc = Enable any kind of patching? Inherently enables engine patching.
tab-sanabi-patch-content = Patch content
tab-sanabi-patch-content-desc = If checked, then both engine and content will be patched. Otherwise, only patches engine. Obviously only applies if patching is enabled.
tab-sanabi-hwid-patch = Enable HWID spoofing patch
tab-sanabi-hwid-patch-desc = Patches out HWID to be spoofed when connecting to a server. Only applies if engine patching is enabled. Based on the account's seed configured in the config.
tab-sanabi-fullscreen-patch = Borderless windowed as fullscreen patch
tab-sanabi-fullscreen-patch-desc = Patches out RT's implementation of fullscreen and converts it to be borderless windowed. Only applies if engine patching is enabled. May fix your screen flickering when moving out of focus. Buggy on non-Windows systems.
tab-sanabi-userdata-virt = UserData Virtualisation
tab-sanabi-userdata-virt-desc = Why? SS14 client-side server content has read+write access to a UserData directory, which can be used to save data across sessions, and also be used against *you*. Enabling this will prevent writes to this directory from being saved to the disk, however reads can still happen.
tab-sanabi-heading-external-mods = External mods
tab-sanabi-enable-external-mods = Enable external mods
tab-sanabi-enable-external-mods-desc = If patching is enabled, do we patch external mods; those that are in the mod's mod directory? Zip-file mods larger than 45MiB uncompressed will not be extracted fully and will most likely crash the game upon load.
tab-sanabi-external-mods-warning = Loaded external mods are not checked for malware and therefore may pose a risk to your computer; enable external mods at your own risk.
tab-sanabi-selected-external-mods = Selected external mods
tab-sanabi-rescan-mods = Rescan mods
tab-sanabi-mod-directory = Mod Directory
tab-sanabi-heading-spoofing = Spoofing
tab-sanabi-heading-fingerprint = Fingerprint
tab-sanabi-pass-fingerprint = Pass launcher fingerprint
tab-sanabi-pass-fingerprint-desc = Should the launcher pass it's fingerprint to everything via http? Turning this off may be sus.
tab-sanabi-spoof-fingerprint = Spoof launcher fingerprint
tab-sanabi-spoof-fingerprint-desc = If passing the launcher fingerprint, do we create and use new, spoofed random one every time the launcher is started?
tab-sanabi-heading-hwid = HWID
tab-sanabi-send-hwid = Send HWID to server
tab-sanabi-send-hwid-desc = When connecting to a server, willingly send HWID to Robust Auth? Modern servers require this otherwise you get disconnected with an appropriate message. Different from patching out the HWID.
tab-sanabi-seed-desc = Seed to use when generating spoofed HWID and spoofed fingerprint. This is interpreted as an unsigned 64-bit integer [ulong]; it is 20 digits at maximum.
tab-sanabi-regenerate-seed = Regenerate account seed
tab-sanabi-heading-misc = Misc.
sandbox-open-window-title = Space Station 14
sandbox-open-question-link = The game wants to open this link in your browser:
sandbox-open-question-folder = The game wants to open this folder:
sandbox-open-button-open = Open
sandbox-open-button-ignore = Ignore
tab-sanabi-sandbox-game = Run the game in a sandbox (experimental)
tab-sanabi-sandbox-game-desc = Keeps the game away from your files, other programs and local network, even if a server hacks it. Needs the "bubblewrap" package, and on X11 also "cage"; the game won't start without them. The game can play sound but not use your microphone, and asks before opening links. If you close the launcher, it keeps running hidden until the game exits.
tab-sanabi-sandbox-copy = Copy
tab-sanabi-sandbox-check-again = Check again
tab-sanabi-sandbox-problem-missing-command = The game won't start: the sandbox needs "bubblewrap", which isn't installed. Run this in a terminal, then check again:
tab-sanabi-sandbox-problem-missing = The game won't start: the sandbox needs "bubblewrap", which isn't installed. Install the package of that name, then check again.
tab-sanabi-sandbox-problem-outdated = The game won't start: your version of "bubblewrap" is too old, the sandbox needs 0.8.0 or newer. Update your system. If it's still too old then, your distribution's release doesn't have a newer one.
tab-sanabi-sandbox-problem-blocked = The game won't start: this system doesn't let "bubblewrap" create the sandbox. It says:
tab-sanabi-sandbox-problem-apparmor = The game won't start: this system's AppArmor rules block the sandbox. Ubuntu 24.04 and newer, and systems based on it, do that by default.
tab-sanabi-sandbox-problem-apparmor-command = The game won't start: this system's AppArmor rules block the sandbox. Ubuntu has a rule that allows it, but it isn't turned on. Run this in a terminal to turn it on, then check again:
tab-sanabi-sandbox-problem-cage-command = The game won't start: you're using X11, where the sandbox also needs "cage". It gives the game a separate window, so that it can't see what you type in other programs. Run this in a terminal, then check again. Or choose Wayland on your system's login screen, if it has that.
tab-sanabi-sandbox-problem-cage = The game won't start: you're using X11, where the sandbox also needs "cage". It gives the game a separate window, so that it can't see what you type in other programs. Install the package of that name, then check again. Or choose Wayland on your system's login screen, if it has that.
tab-sanabi-sandbox-problem-other = The game won't start, because the sandbox doesn't work here:
tab-sanabi-start-on-login-menu = Start launcher on login menu
tab-sanabi-start-on-login-menu-desc = Should the launcher start on the login menu (where no external API has yet been queried) or on the homepage (where hub API is likely to be queried). Useless 98% of the time.
# Server-ping controls were permanently removed: launcher-originated pings before connecting are a detection vector.
tab-sanabi-prioritise-downloads = Prioritise downloads
tab-sanabi-prioritise-downloads-desc = Download servers and engines as fast as possible: uses more connections at once and holds back the launcher's other traffic until it's done. Turn this off if downloads slow down everything else on your network too much.
tab-sanabi-allow-refresh-all-tokens = Allow refreshing all account tokens at once
tab-sanabi-allow-refresh-all-tokens-desc = Refreshing all tokens contacts the auth servers for every account at the same time, which can link your accounts to each other. Turn this off to disable the button in the account menu.
tab-sanabi-heading-visual = Visual
tab-sanabi-acrylic-blur = Use acrylic blur effect for homepage
tab-sanabi-acrylic-blur-desc = Forcefully disable transitioning images and use acrylic blur background on the homepage.
tab-sanabi-heading-debug = Debug
tab-sanabi-debug-mode = Debug mode
tab-sanabi-debug-mode-desc = Debug mode for Harmony. If on, a dump of IL logs will be generated and added to your desktop when the game is launched.
tab-sanabi-wait-for-debugger = Wait for debugger to attach before starting game
tab-sanabi-wait-for-debugger-desc = After launching the game process, should the game wait for a debugger to attach before doing anything? Only use if you know what you're doing.
tab-sanabi-open-data-directory = Open Launcher Data Directory

## Strings for the "Proxy" tab

tab-proxy-title = Proxy
tab-proxy-heading = Proxy profiles
tab-proxy-desc = A profile routes the launcher and/or the game through proxies. Profiles are shared between accounts; each account remembers which one it uses, and new accounts start with none. While a profile is in use, nothing connects until its proxies pass a check, and if any of them stops working, all connections are blocked until it works again or you pick another profile.
tab-proxy-scope-account = Profile used by account { $username }:
tab-proxy-scope-logged-out = Profile used while logged out:
tab-proxy-no-profile = No proxy
tab-proxy-no-profile-summary = Everything connects directly.
# Shown under each profile in the list
tab-proxy-profile-summary = Launcher: { $launcher } · Game: { $game }
tab-proxy-default-name = Profile { $number }
tab-proxy-add = Add profile
tab-proxy-remove = Remove profile
tab-proxy-recheck = Check now
tab-proxy-status-off = No proxy in use. Connections are direct.
tab-proxy-status-checking = Checking the proxies… connections wait until the check finishes.
tab-proxy-status-working = Proxies working (last checked { $time }).
tab-proxy-status-failed = Proxy not working: all connections are blocked.
tab-proxy-status-rechecking = (re-checking…)
tab-proxy-editor-heading = Edit profile
tab-proxy-name = Profile name
tab-proxy-launcher-heading = Launcher proxy
tab-proxy-launcher-enable = Send launcher traffic through a proxy
tab-proxy-launcher-desc = Everything the launcher itself sends: hub and server lists, server info, logins, game downloads. Supports HTTP, HTTPS, SOCKS4a and SOCKS5. Server pings are permanently disabled because pre-connect probes from the launcher are a detection vector.
tab-proxy-game-heading = Game proxy
tab-proxy-game-enable = Send game traffic through a proxy
tab-proxy-game-desc = The game's UDP connection to the server, plus its own web requests (such as the auth server check while joining). Must be SOCKS5, the only common proxy protocol that carries UDP. Without a game proxy the game connects directly, even if the launcher is proxied.
tab-proxy-protocol = Protocol:
tab-proxy-protocol-socks5-only = SOCKS5 (TCP + UDP)
tab-proxy-host = Host
tab-proxy-port = Port
tab-proxy-username = Username (optional)
tab-proxy-password = Password (optional)
tab-proxy-socks4-password-note = SOCKS4a has no passwords; only the username is sent, as the user ID. Plain SOCKS4 doesn't work for the launcher, as it would look up host names outside the proxy; use SOCKS4a or SOCKS5.
tab-proxy-copy-launcher = Copy from launcher proxy
tab-proxy-credentials-note = Proxy usernames and passwords are stored unencrypted in the launcher's settings.
tab-proxy-save = Save
tab-proxy-revert = Revert
tab-proxy-unsaved = Unsaved changes
tab-proxy-which-launcher = Launcher
tab-proxy-which-game = Game
tab-proxy-error-name = Give the profile a name.
tab-proxy-error-bad-host = { $which } proxy: enter a host name or IP address.
tab-proxy-error-bad-port = { $which } proxy: the port must be a number from 1 to 65535.
tab-proxy-error-no-udp = The game proxy must be SOCKS5.
tab-proxy-error-credentials-too-long = { $which } proxy: the username and password can be at most 255 bytes each.

## Strings for the proxy banner shown above the header while a proxy profile is in use

proxy-banner-profile = Proxy: { $name }
proxy-banner-login-profile = Proxy for this login: { $name }
proxy-banner-login-direct = This login uses no proxy
proxy-banner-details = Launcher: { $launcher }   ·   Game: { $game }
proxy-banner-direct = direct
proxy-banner-status-working = working
proxy-banner-status-checking = checking…
proxy-banner-status-login = checked when you log in
proxy-banner-status-failed = NOT WORKING, all connections blocked
proxy-banner-tooltip = Click to manage proxy profiles.

connecting-status-proxy-unavailable = The proxy profile in use isn't working, so connecting is blocked. Fix it or pick another profile in the Proxy tab.
connecting-status-login-expired = Your login has expired, so the game can't connect. Log in again and retry.
connecting-status-update-error-insecure-engine = This server needs an engine version with known security problems, so the launcher won't start it. Wait for the server to update, then try again.

## Strings for the banner shown while a connection / content download runs in the background

connecting-status-reconnecting = Connection lost, retrying… Nothing downloaded so far is lost.
connecting-background = Hide
connecting-background-tooltip = Keep downloading in the background. The game starts on its own once it's done.
connecting-banner-tooltip = Click to show the connection window.

## First-launch privacy notice (SanabiPrivacyNoticeView)

sanabi-privacy-notice-title = ⚠  READ THIS: YOUR PRIVACY  ⚠
sanabi-privacy-notice-ok = I understand

sanabi-privacy-notice-body =
    SanabiLauncher is built to protect your privacy AND to look like the normal Space Station 14 launcher on the network, so game servers can't tell you apart from a vanilla player.

    Out of the box it already protects you: it reports the same version string as the vanilla launcher, can spoof your hardware ID and launcher fingerprint, routes traffic through fail-closed proxy profiles (never a direct connection when a proxy is down), never pings servers, and removes your username and identifiers from the logs you might share for support.

    FOR MAXIMUM PRIVACY — at the cost of looking LESS like the vanilla launcher, which can make the fork EASIER to detect — you can:
      • Pick a Proxy profile in the Proxy tab so game servers never see your real IP.
      • Turn on fingerprint spoofing and stop sending your HWID.
      • Start on the login menu so nothing is contacted until you choose.
      • Turn off "mimic upstream requests" so the launcher stops making the extra request that only exists to look vanilla.

    Every lock-down trades blending-in for privacy: the more vanilla behaviour you switch off, the more your launcher stands out as a fork. Only you can judge that trade-off for the servers you play on.

    The full list of privacy settings — including advanced, config-only ones — is in the Readme's Privacy section. You will only see this notice once.

## Auth errors
auth-server-url-invalid-title = Invalid auth server address
auth-server-url-invalid-message = Enter a full address starting with https:// or http://, without commas or | characters. Nothing was sent.
auth-error-connection = Could not communicate with the authentication server. See the launcher log for details.

## Strings for the server list and its entries

server-entry-advertised-address = Advertised address: { $address }
server-entry-host-address = Host address: { $address }
server-entry-host-fetching = Fetching host…
server-entry-host-hidden-proxy = N/A [hidden while a proxy profile is in use]
server-entry-host-bad-uri = ERR [bad URI]
server-entry-host-lookup-failed = ERR [couldn't get host IP]
server-entry-host-default-port = { $address } [unspecified port; defaulting to { $port }]
server-entry-estimated-ping = Estimated ping: N/A [server pings permanently disabled]
server-entry-map = Map: { $map }
server-entry-gamemode = Gamemode: { $gamemode }
server-entry-undetermined = Undetermined (check status on serverlist)
server-entry-not-available = N/A
server-entry-hub-unknown = N/A (This is a bug!)
tab-servers-list-status-updating = Updating servers…

## Home tab: favorites and opening files
tab-home-duplicate-favorite-title = Already a favorite
tab-home-duplicate-favorite-message = A server with this address is already in your favorites.
tab-home-open-file-error-title = Could not open the file
tab-home-open-file-error-not-logged-in = Log in to run a replay or content bundle.
tab-home-open-file-error-connecting = Finish or cancel the current connection before opening a file.
tab-home-open-file-error-not-zip = This is not a replay or content bundle. Choose a .zip file.

login-login-email-hint = If you've already added this account, log in with its username instead, so its own proxy and fingerprint are used.
login-forgot-custom-server = This account's auth server isn't the official one. Reset the password on that server's website.
