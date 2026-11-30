#!/bin/sh
# Leaf Node for Linux. Use the terminal command in Leaf under Compute > Nodes > Add a node.
# That command verifies this script against the signed release and passes the verified archive details.
# This installer checks the archive before invoking Leaf Node's per-user installation.
# Pairing is a separate step. Use --keep-running-when-logged-out to enable systemd user lingering.
# LEAF_NODE_HOME can isolate a test installation from the user's normal Leaf Node data and startup.
set -eu

say() { printf 'leaf-node installer: %s\n' "$*" >&2; }
die() { say "$*"; exit 1; }

action=install
install_options=""
archive_url=""
archive_sha=""
archive_size=""
while [ "$#" -gt 0 ]; do
  case "$1" in
    --uninstall) action=uninstall ;;
    --keep-running-when-logged-out) install_options="--keep-running-when-logged-out" ;;
    --archive-url|--sha256|--size)
      [ "$#" -ge 2 ] || die "missing value for $1."
      case "$1" in
        --archive-url) archive_url="$2" ;;
        --sha256) archive_sha="$2" ;;
        --size) archive_size="$2" ;;
      esac
      shift ;;
    *) die "unknown option '$1'." ;;
  esac
  shift
done

[ "$(id -u)" -ne 0 ] || die "run this as your own user, not as root: leaf-node installs into your home directory."
case "$(uname -s)/$(uname -m)" in
  Linux/x86_64) ;;
  *) die "this installer is for Linux on x86_64; this machine is $(uname -s)/$(uname -m)." ;;
esac

if [ -n "${LEAF_NODE_HOME:-}" ]; then
  programs="$LEAF_NODE_HOME/programs"
else
  programs="${XDG_DATA_HOME:-$HOME/.local/share}/leaf-node"
fi

# The installed agent, from current.json (empty when none is installed).
installed() {
  [ -f "$programs/current.json" ] || return 0
  folder="$(python3 -I -c 'import json,sys; print(json.load(open(sys.argv[1]))["path"])' "$programs/current.json" 2>/dev/null)" || return 0
  [ -x "$folder/leaf-node" ] && printf '%s\n' "$folder/leaf-node"
  return 0
}

if [ "$action" = uninstall ]; then
  agent="$(installed)"
  [ -n "$agent" ] || { say "leaf-node is not installed."; exit 0; }
  exec "$agent" uninstall
fi

case "$archive_url" in https://*) ;; *) die "copy the install command from Leaf to supply the verified HTTPS archive." ;; esac
case "$archive_sha" in ''|*[!0-9a-f]*) die "invalid archive hash." ;; esac
[ "${#archive_sha}" -eq 64 ] || die "invalid archive hash."
case "$archive_size" in ''|*[!0-9]*|0) die "invalid archive size." ;; esac

for tool in curl tar sha256sum python3 mktemp; do
  command -v "$tool" >/dev/null 2>&1 || die "'$tool' is required and was not found."
done

work="$(mktemp -d "${TMPDIR:-/tmp}/leaf-node-install.XXXXXXXX")"
trap 'rm -rf "$work"' EXIT INT TERM

say "downloading Leaf Node..."
curl -fsSL --proto '=https' --tlsv1.2 --retry 3 -o "$work/leaf-node-linux-x64.tar.gz" "$archive_url" \
  || die "could not download Leaf Node."
[ "$(wc -c < "$work/leaf-node-linux-x64.tar.gz" | tr -d ' ')" = "$archive_size" ] \
  && [ "$(sha256sum "$work/leaf-node-linux-x64.tar.gz" | cut -d' ' -f1)" = "$archive_sha" ] \
  || die "the download does not match the release manifest; nothing was installed."
mkdir "$work/leaf-node"
tar -xzf "$work/leaf-node-linux-x64.tar.gz" -C "$work/leaf-node" --no-same-owner \
  || die "the download is not a leaf-node archive."
[ -x "$work/leaf-node/leaf-node" ] || die "the archive has no leaf-node executable."

say "installing (an installed leaf-node is stopped and upgraded)..."
# shellcheck disable=SC2086 # install_options is empty or one fixed flag
"$work/leaf-node/leaf-node" install $install_options

shim="$HOME/.local/bin/leaf-node"
[ -z "${LEAF_NODE_HOME:-}" ] || shim="$LEAF_NODE_HOME/bin/leaf-node"
say "done. Pair this machine with the code from Leaf (Compute > Nodes > Add a node):"
say "  $shim pair --server https://<leaf address> --code <code>"
