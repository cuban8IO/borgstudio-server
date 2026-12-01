#!/usr/bin/env bash
# Removes the BorgStudio Server service and program.
#
#   sudo /opt/borgstudio-server/uninstall.sh           keeps data/ and borgstudio-server.json
#   sudo /opt/borgstudio-server/uninstall.sh --purge   also deletes them and the "borgstudio" user
#   sudo /opt/borgstudio-server/uninstall.sh --shares  only removes mounting and SMB/NFS shares (the
#                                                      console command "shares off"); the server stays
set -euo pipefail

INSTALL_DIR=/opt/borgstudio-server
SERVICE=borgstudio-server
SERVICE_USER=borgstudio
CONFIG=borgstudio-server.json

# --- Console output (same look in all BorgStudio Server scripts) -------------------------------
if [[ -t 1 && -z "${NO_COLOR:-}" ]]; then
  BOLD=$'\e[1m' RESET=$'\e[0m' GREEN=$'\e[38;5;48m' PINK=$'\e[38;5;205m'
  RED=$'\e[38;5;203m' GRAY=$'\e[38;5;245m' INTERACTIVE=1
else
  BOLD='' RESET='' GREEN='' PINK='' RED='' GRAY='' INTERACTIVE=0
fi
LOG=$(mktemp -t borgstudio-uninstall-XXXXXX.log)
# The log stays only when something went wrong.
cleanup() {
  local status=$?
  if [[ $status -eq 0 ]]; then rm -f "$LOG"; fi
  exit "$status"
}
trap cleanup EXIT

banner() {
  printf '%s%s' "$GREEN" "$BOLD"
  cat << 'EOF'
  ____                  ____  _             _ _
 | __ )  ___  _ __ __ _/ ___|| |_ _   _  __| (_) ___
 |  _ \ / _ \| '__/ _` \___ \| __| | | |/ _` | |/ _ \
 | |_) | (_) | | | (_| |___) | |_| |_| | (_| | | (_) |
 |____/ \___/|_|  \__, |____/ \__|\__,_|\__,_|_|\___/
EOF
  printf '                  |___/ %sS E R V E R%s\n\n  %s%s%s\n\n' "$PINK" "$RESET" "$GRAY" "$1" "$RESET"
}
ok() { printf ' %s✔%s %s\n' "$GREEN" "$RESET" "$*"; }
info() { printf ' %s•%s %s\n' "$GRAY" "$RESET" "$*"; }
fail() {
  printf ' %s✖%s %s\n' "$RED" "$RESET" "$*" >&2
  if [[ -s "$LOG" ]]; then
    printf '\n %sLast lines of %s:%s\n' "$GRAY" "$LOG" "$RESET" >&2
    tail -n 15 "$LOG" | sed 's/^/   /' >&2
  fi
  exit 1
}
step() {
  local message=$1
  shift
  if [[ $INTERACTIVE -eq 1 ]]; then
    "$@" >> "$LOG" 2>&1 < /dev/null &
    local pid=$! frame=0 frames=(⠋ ⠙ ⠹ ⠸ ⠼ ⠴ ⠦ ⠧ ⠇ ⠏)
    while kill -0 "$pid" 2> /dev/null; do
      printf '\r %s%s%s %s' "$PINK" "${frames[frame++ % 10]}" "$RESET" "$message"
      sleep 0.1
    done
    printf '\r\e[K'
    if wait "$pid"; then ok "$message"; else fail "$message"; fi
  elif "$@" >> "$LOG" 2>&1 < /dev/null; then
    ok "$message"
  else
    fail "$message"
  fi
}
# ------------------------------------------------------------------------------------------------

purge=0
shares_only=0
case "${1:-}" in
  --purge) purge=1 ;;
  --shares) shares_only=1 ;;
  "") ;;
  *)
    echo "Usage: $0 [--purge | --shares]" >&2
    exit 2
    ;;
esac

if [[ $shares_only -eq 1 ]]; then
  banner "Removing mounting and shares (the server stays)"
elif [[ $purge -eq 1 ]]; then
  banner "Removing the program and all data"
else
  banner "Removing the program (data and configuration stay)"
fi

[[ $EUID -eq 0 ]] || fail "Run as root, e.g.: sudo $0"

# The share helper unmounts everything when it stops; Samba keeps running without BorgStudio's shares.
remove_shares() {
  systemctl disable --now borgstudio-server-shares 2> /dev/null || true
  rm -f /etc/systemd/system/borgstudio-server-shares.service
  systemctl daemon-reload
  rm -rf /etc/samba/borgstudio.d /etc/samba/borgstudio.conf
  rm -f /etc/exports.d/borgstudio-*.exports
  if command -v exportfs > /dev/null; then
    exportfs -ra 2> /dev/null || true
  fi
  if [[ -f /etc/samba/smb.conf ]]; then
    sed -i -e '/# BorgStudio Server: shares of mounted archives/d' -e '\|include = /etc/samba/borgstudio.conf|d' \
      -e '\|username map = /etc/samba/borgstudio-users.map|d' /etc/samba/smb.conf
  fi
  if [[ -f /etc/samba/borgstudio-users.map ]]; then
    while read -r account _; do
      [[ "$account" == bs_* ]] || continue
      smbpasswd -x "$account" > /dev/null 2>&1 || true
      userdel "$account" > /dev/null 2>&1 || true
    done < /etc/samba/borgstudio-users.map
    rm -f /etc/samba/borgstudio-users.map
  fi
  systemctl reload smbd 2> /dev/null || systemctl reload smb 2> /dev/null || true
}
if [[ $shares_only -eq 1 ]]; then
  if [[ -f /etc/systemd/system/borgstudio-server-shares.service ]]; then
    step "Removing the share helper and BorgStudio's SMB/NFS shares" remove_shares
  fi
  echo
  ok "Mounting and shares are removed; FUSE, Samba and the NFS server stay installed. Set up again with: shares on"
  echo
  exit 0
fi

remove_service() {
  systemctl disable --now "$SERVICE" 2> /dev/null || true
  rm -f "/etc/systemd/system/$SERVICE.service"
  systemctl daemon-reload
}
step "Stopping and removing the service $SERVICE" remove_service

if [[ -f /etc/systemd/system/borgstudio-server-shares.service ]]; then
  step "Removing the share helper and BorgStudio's SMB shares" remove_shares
fi

# The console commands (links to console.sh) and the status at login.
remove_console() {
  local link
  for link in /usr/local/bin/borgstudio /usr/local/bin/status /usr/local/bin/shares /usr/local/bin/logs /usr/local/bin/reset-admin; do
    if [[ -L "$link" && "$(readlink "$link")" == "$INSTALL_DIR/console.sh" ]]; then
      rm -f "$link"
    fi
  done
  rm -f /etc/profile.d/borgstudio-server.sh
  for rc in /etc/bash.bashrc /etc/bashrc; do
    [[ -f "$rc" ]] && sed -i '/# BorgStudio Server: status at login$/d' "$rc"
  done
  return 0
}
step "Removing the console commands" remove_console

if [[ -d "$INSTALL_DIR" ]]; then
  if [[ $purge -eq 1 ]]; then
    step "Deleting $INSTALL_DIR with all data" rm -rf "$INSTALL_DIR"
  else
    step "Deleting the program files" \
      find "$INSTALL_DIR" -mindepth 1 -maxdepth 1 ! -name data ! -name "$CONFIG" -exec rm -rf {} +
  fi
fi

if [[ $purge -eq 1 ]] && id -u "$SERVICE_USER" > /dev/null 2>&1; then
  step "Removing the system user $SERVICE_USER" userdel "$SERVICE_USER"
fi

echo
if [[ $purge -eq 1 ]]; then
  ok "BorgStudio Server was removed, including its data."
else
  ok "BorgStudio Server was removed."
  info "Data and configuration remain in $INSTALL_DIR; install again to use them, or run with --purge to delete them."
fi
