#!/bin/sh
# Installs, updates or removes SanabiLauncher for the current user. No root needed.
#   sh install.sh               install, or update an existing install
#   sh install.sh --uninstall   remove the program (accounts and settings are kept)
set -eu

die() { echo "install.sh: $*" >&2; exit 1; }

[ "$(id -u)" -ne 0 ] || die "run this as your own user, not root"

DATA_HOME="${XDG_DATA_HOME:-$HOME/.local/share}"
case "$DATA_HOME" in
    /*) ;;
    *) die "XDG_DATA_HOME and HOME must be absolute paths: $DATA_HOME" ;;
esac
# These would need escaping inside the menu entry.
case "$DATA_HOME" in
    *[\"\`\$\\%]*) die "cannot install under a path containing \" \` \$ \\ or %: $DATA_HOME" ;;
esac

# There is one fixed location, so that nothing else ever ends up being deleted. To keep the launcher somewhere else,
# run SS14.Launcher from the extracted zip, or make this a symlink.
LINK="$DATA_HOME/SanabiLauncher"
DEST=$(readlink -m "$LINK")
STAGING="$DEST.new"
OLD="$DEST.old"
DESKTOP_FILE="$DATA_HOME/applications/sanabi-launcher.desktop"
MARKER=".sanabi-install"
# Everything publish.py puts in the Linux zip. Only these are copied, as the zip may have been extracted into a
# folder that holds other things, like Downloads.
PACKAGE="SS14.Launcher install.sh icon.png bin_x64 bin_arm64 dotnet_x64 dotnet_arm64"

# Only ever replace or delete a directory that this script created, or an empty one.
for dir in "$DEST" "$STAGING" "$OLD"; do
    if [ -e "$dir" ] && [ ! -f "$dir/$MARKER" ]; then
        if [ ! -d "$dir" ] || [ -n "$(ls -A "$dir")" ]; then
            die "$dir exists but was not created by this script; move it away"
        fi
    fi
done

for exe in /proc/[0-9]*/exe; do
    case "$(readlink "$exe" 2>/dev/null || true)" in
        "$DEST"/*) die "close the launcher and the game first" ;;
    esac
done

# Recover from an update that was killed partway.
if [ ! -e "$DEST" ] && [ -d "$OLD" ]; then
    mv "$OLD" "$DEST"
fi
rm -rf "$STAGING" "$OLD"

case "${1:-}" in
    "") ;;
    --uninstall)
        [ -f "$DEST/$MARKER" ] || die "nothing is installed in $LINK"
        rm -rf "$DEST"
        [ ! -L "$LINK" ] || rm -f "$LINK"
        rm -f "$DESKTOP_FILE"
        echo "Removed SanabiLauncher. Accounts and settings in $DATA_HOME/Space Station 14 were kept."
        exit 0
        ;;
    *) die "unknown option: $1" ;;
esac

SOURCE=$(dirname "$(readlink -f "$0")")
for required in SS14.Launcher bin_x64/SS14.Launcher bin_x64/loader/SS14.Loader dotnet_x64/dotnet; do
    [ -f "$SOURCE/$required" ] || die "$required is missing; extract the whole zip again and run install.sh from there"
done
[ "$SOURCE" != "$DEST" ] || die "run install.sh from a freshly extracted zip, not from the installed copy"

# Copy next to the target first, so a failed copy (full disk, Ctrl+C) leaves the old install working.
cleanup() {
    rm -rf "$STAGING"
    # Put the old install back if the new one never took its place.
    if [ -e "$OLD" ] && [ ! -e "$DEST" ]; then
        mv "$OLD" "$DEST"
    fi
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM
mkdir -p "$STAGING"
touch "$STAGING/$MARKER"
for item in $PACKAGE; do
    [ ! -e "$SOURCE/$item" ] || cp -R "$SOURCE/$item" "$STAGING/"
done
# Some archive tools drop the executable bits.
for exe in "$STAGING"/SS14.Launcher "$STAGING"/bin_*/SS14.Launcher "$STAGING"/bin_*/loader/SS14.Loader "$STAGING"/dotnet_*/dotnet; do
    [ ! -f "$exe" ] || chmod +x "$exe"
done

# Swap by renaming, so there is never a half-deleted install.
[ ! -e "$DEST" ] || mv "$DEST" "$OLD"
mv "$STAGING" "$DEST"
rm -rf "$OLD" || echo "install.sh: could not delete all of the old install, left in $OLD" >&2

# An entry that already starts this install is left alone, to keep any edits to it.
if ! grep -qF -e "$LINK/SS14.Launcher" "$DESKTOP_FILE" 2>/dev/null; then
    mkdir -p "$(dirname "$DESKTOP_FILE")" && cat > "$DESKTOP_FILE" <<DESKTOP || echo "install.sh: installed, but could not add the menu entry" >&2
[Desktop Entry]
Type=Application
Name=SanabiLauncher
Exec="$LINK/SS14.Launcher" %u
Icon=$LINK/icon.png
Categories=Game;
Terminal=false
StartupWMClass=SS14.Launcher
DESKTOP
fi

echo "Installed to $LINK. Start SanabiLauncher from your application menu, or run $LINK/SS14.Launcher"
