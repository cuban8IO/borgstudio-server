#!/usr/bin/env bash
# BorgStudio Server's commands on the console, set up by install.sh as links in /usr/local/bin:
#
#   status          the server's state, its version and the commands (also shown when root logs in)
#   borgstudio      a menu with everything below
#   shares on|off   set up or remove mounting archives and sharing them over SMB/NFS
#   logs [shares]   follow the server's (or the share helper's) log
#   reset-admin     when locked out of the web interface
#
# "update" (installations made with lxc-install.sh) stays a command of its own.
set -uo pipefail

INSTALL_DIR=/opt/borgstudio-server
SERVICE=borgstudio-server
SHARES_SERVICE=borgstudio-server-shares
SERVICE_USER=borgstudio
CONFIG=borgstudio-server.json
REPOSITORY=cuban8IO/borgstudio-server
SETTINGS_DIR=/etc/borgstudio-server
NO_LOGIN_STATUS=$SETTINGS_DIR/no-login-status

# --- Console output (same look in all BorgStudio Server scripts) -------------------------------
if [[ -t 1 && -z "${NO_COLOR:-}" ]]; then
  BOLD=$'\e[1m' RESET=$'\e[0m' GREEN=$'\e[38;5;48m' PINK=$'\e[38;5;205m'
  ORANGE=$'\e[38;5;214m' RED=$'\e[38;5;203m' GRAY=$'\e[38;5;245m'
else
  BOLD='' RESET='' GREEN='' PINK='' ORANGE='' RED='' GRAY=''
fi
fail() {
  printf ' %s✖%s %s\n' "$RED" "$RESET" "$*" >&2
  exit 1
}
need_root() {
  [[ $EUID -eq 0 ]] || fail "Run as root, e.g.: sudo $1"
}
# ------------------------------------------------------------------------------------------------

config_port() {
  grep -A3 "\"$1\"" "$INSTALL_DIR/$CONFIG" 2> /dev/null | grep -o '"Port": *[0-9]*' | grep -o '[0-9]*$' || true
}

# "running" (green), "stopped"/"failed" (red) or "not set up" (gray) for a systemd service.
service_state() {
  local state
  if ! systemctl cat "$1" > /dev/null 2>&1; then
    printf '%snot set up%s' "$GRAY" "$RESET"
    return
  fi
  state=$(systemctl is-active "$1" 2> /dev/null || true)
  case "$state" in
    active) printf '%s● running%s' "$GREEN" "$RESET" ;;
    activating | reloading) printf '%s● starting%s' "$ORANGE" "$RESET" ;;
    failed) printf '%s● failed%s' "$RED" "$RESET" ;;
    *) printf '%s● stopped%s' "$RED" "$RESET" ;;
  esac
}

shares_set_up() { [[ -f "/etc/systemd/system/$SHARES_SERVICE.service" ]]; }

# The kernel's NFS server runs on the machine itself, in VMs and in privileged containers.
nfs_possible() {
  local virt
  virt=$(systemd-detect-virt --container 2> /dev/null || true)
  case "$virt" in
    "" | none) return 0 ;;
    lxc) awk '$1 == 0 && $2 == 0 { found = 1 } END { exit !found }' /proc/self/uid_map ;;
    *) return 1 ;;
  esac
}

channel() { cat "$SETTINGS_DIR/channel" 2> /dev/null || echo stable; }

# The newest version of the channel, asked from GitHub for at most two seconds (empty when offline).
newest_version() {
  local rid url
  case "$(uname -m)" in
    x86_64) rid=linux-x64 ;;
    aarch64 | arm64) rid=linux-arm64 ;;
    *) return 0 ;;
  esac
  if [[ "$(channel)" == dev ]]; then
    url="https://github.com/$REPOSITORY/releases/download/dev/SHA256SUMS"
  else
    url="https://github.com/$REPOSITORY/releases/latest/download/SHA256SUMS"
  fi
  command -v curl > /dev/null || return 0
  curl -fsSL --max-time 2 "$url" 2> /dev/null \
    | grep -o "BorgStudio\.Server-.*-$rid\.tar\.gz" | head -n 1 \
    | sed -e 's/^BorgStudio\.Server-//' -e "s/-$rid\.tar\.gz\$//" || true
}

# row <label> <value>: one line of the overview.
row() { printf '   %s%-15s%s %s\n' "$GRAY" "$1" "$RESET" "$2"; }
command_row() { printf '   %s%-15s%s %s\n' "$BOLD" "$1" "$RESET" "$2"; }

show_status() {
  local installed newest version_text address port ssh_port mounts fuse samba nfs disk since
  installed=$(cat "$INSTALL_DIR/VERSION" 2> /dev/null || echo "not installed")
  newest=$(newest_version)

  version_text="$installed"
  [[ -f "$SETTINGS_DIR/channel" ]] && version_text+=" ${GRAY}(channel $(channel))${RESET}"
  if [[ -z "$newest" ]]; then
    version_text+="  ${GRAY}newest version unknown (offline)${RESET}"
  elif [[ "$newest" == "$installed" ]]; then
    version_text+="  ${GREEN}✔ up to date${RESET}"
  elif [[ "$(channel)" == dev || "$(printf '%s\n%s\n' "$installed" "$newest" | sort -V | tail -n 1)" == "$newest" ]]; then
    version_text+="  ${ORANGE}${BOLD}$newest is available${RESET}"
    command -v update > /dev/null && version_text+=" ${ORANGE}→ update${RESET}"
  fi

  address=$(hostname -I 2> /dev/null | awk '{print $1}')
  port=$(config_port Https)
  ssh_port=$(config_port Ssh)
  since=$(systemctl show -p ActiveEnterTimestamp --value "$SERVICE" 2> /dev/null | awk '{print $2, $3}')

  printf '\n   %s%sBorgStudio Server%s %s\n\n' "$GREEN" "$BOLD" "$RESET" "$version_text"
  row "Server" "$(service_state "$SERVICE")${since:+ ${GRAY}since $since${RESET}}"
  row "Address" "https://${address:-$(hostname)}:${port:-8443}/"
  if [[ -r "$INSTALL_DIR/data/setup-code.txt" ]]; then
    row "Setup code" "${PINK}${BOLD}$(cat "$INSTALL_DIR/data/setup-code.txt")${RESET} – open the address to create the first administrator"
  fi
  row "SSH for borg" "port ${ssh_port:-2222}"

  if shares_set_up; then
    mounts=$(awk -v dir="$INSTALL_DIR/data/mounts/" 'index($2, dir) == 1 && $3 ~ /fuse/' /proc/mounts 2> /dev/null | wc -l)
    row "Share helper" "$(service_state "$SHARES_SERVICE")  ${GRAY}$mounts mounted${RESET}"
    if command -v smbd > /dev/null; then
      samba=$(service_state smbd)
      [[ "$samba" == *"not set up"* ]] && samba=$(service_state smb)
    else
      samba="${GRAY}not installed${RESET}"
    fi
    row "SMB (Samba)" "$samba"
    if ! nfs_possible; then
      nfs="${GRAY}not possible here (unprivileged container or Docker)${RESET}"
    elif [[ -e /proc/fs/nfsd/threads ]] && command -v exportfs > /dev/null; then
      nfs="${GREEN}● running${RESET}"
    else
      nfs="${GRAY}not running${RESET}"
    fi
    row "NFS" "$nfs"
  else
    row "Mount + shares" "${GRAY}off${RESET} – set up with: shares on"
  fi

  if [[ -e /dev/fuse ]]; then
    fuse="${GREEN}available${RESET}"
  else
    fuse="${ORANGE}missing${RESET} ${GRAY}(Proxmox: container → Options → Features → FUSE)${RESET}"
  fi
  row "FUSE" "$fuse"
  row "borg" "$(cat "$INSTALL_DIR/borg/VERSION" 2> /dev/null || echo "not installed")"
  disk=$(df -h --output=avail,size "$INSTALL_DIR" 2> /dev/null | tail -n 1 | awk '{print $1 " free of " $2}')
  [[ -n "$disk" ]] && row "Storage" "$disk ${GRAY}($INSTALL_DIR)${RESET}"

  printf '\n   %sCommands%s\n' "$GRAY" "$RESET"
  command_row "borgstudio" "menu with everything below"
  command_row "status" "this overview"
  if command -v update > /dev/null; then
    command_row "update" "install the newest version (update --channel stable|dev switches)"
  fi
  if shares_set_up; then
    command_row "shares off" "remove mounting and SMB/NFS shares"
  else
    command_row "shares on" "mount archives and share them over SMB/NFS"
  fi
  command_row "logs" "follow the server's log (Ctrl+C ends)"
  command_row "reset-admin" "when locked out of the web interface"
  echo
}

shares() {
  case "${1:-}" in
    on)
      need_root "shares on"
      exec "$INSTALL_DIR/install.sh" --with-shares
      ;;
    off)
      need_root "shares off"
      shares_set_up || {
        echo "Mounting and shares are not set up."
        return 0
      }
      if [[ -t 0 ]]; then
        local answer
        read -r -p " Mounted archives are unmounted and their SMB/NFS shares end. Continue? [y/N] " answer
        [[ "$answer" == [yYjJ]* ]] || return 0
      fi
      exec "$INSTALL_DIR/uninstall.sh" --shares
      ;;
    "")
      if shares_set_up; then echo "Mounting and shares are set up (remove with: shares off)."; else echo "Mounting and shares are off (set up with: shares on)."; fi
      ;;
    *)
      echo "Usage: shares on|off" >&2
      return 2
      ;;
  esac
}

logs() {
  case "${1:-}" in
    shares) journalctl -u "$SHARES_SERVICE" -n 100 -f ;;
    "") journalctl -u "$SERVICE" -n 100 -f ;;
    *)
      echo "Usage: logs [shares]" >&2
      return 2
      ;;
  esac
}

reset_admin() {
  need_root "reset-admin"
  runuser -u "$SERVICE_USER" -- "$INSTALL_DIR/BorgStudio.Server" reset-admin "$@"
}

# --- Menu ----------------------------------------------------------------------------------------
pause() {
  echo
  read -r -p " Press Enter to return to the menu " _
}

menu() {
  need_root "borgstudio"
  command -v whiptail > /dev/null || fail "The menu needs whiptail (apt install whiptail); the commands work without it: status"
  local choice items login_text
  while true; do
    items=(status "Show the status")
    if command -v update > /dev/null; then
      items+=(update "Install the newest version (channel $(channel))")
      items+=(channel "Switch between releases and development builds")
    fi
    if shares_set_up; then
      items+=(shares "Remove mounting and SMB/NFS shares")
    else
      items+=(shares "Set up mounting and SMB/NFS shares")
    fi
    items+=(logs "Follow the server's log")
    items+=(restart "Restart the server")
    items+=(reset-admin "Reset an administrator (locked out)")
    if [[ -e "$NO_LOGIN_STATUS" ]]; then login_text="Show the status at login (now: off)"; else login_text="Do not show the status at login (now: on)"; fi
    items+=(login "$login_text")
    items+=(exit "Back to the shell")

    choice=$(whiptail --title "BorgStudio Server $(cat "$INSTALL_DIR/VERSION" 2> /dev/null)" --cancel-button "Exit" \
      --menu "" 20 72 11 "${items[@]}" 3>&1 1>&2 2>&3) || break
    clear
    case "$choice" in
      status)
        show_status
        pause
        ;;
      update)
        update
        pause
        ;;
      channel)
        local target
        target=$(whiptail --title "Channel" --radiolist "\nReleases (stable) or development builds (dev, to try changes before they are released). The database is backed up before switching." 14 72 2 \
          stable "Releases" "$([[ "$(channel)" == stable ]] && echo ON || echo OFF)" \
          dev "Development builds" "$([[ "$(channel)" == dev ]] && echo ON || echo OFF)" \
          3>&1 1>&2 2>&3) || continue
        clear
        [[ "$target" == "$(channel)" ]] || update --channel "$target"
        pause
        ;;
      shares)
        if shares_set_up; then
          whiptail --title "Shares" --yesno "\nRemove mounting and SMB/NFS shares? Mounted archives are unmounted and their shares end." 10 72 || continue
          clear
          "$INSTALL_DIR/uninstall.sh" --shares
        else
          "$INSTALL_DIR/install.sh" --with-shares
        fi
        pause
        ;;
      logs)
        echo " Ctrl+C returns to the menu."
        (trap - INT && journalctl -u "$SERVICE" -n 100 -f) || true
        ;;
      restart)
        if systemctl restart "$SERVICE"; then echo " ✔ The server was restarted."; else echo " ✖ The server did not start: journalctl -u $SERVICE"; fi
        pause
        ;;
      reset-admin)
        local name
        name=$(whiptail --title "Reset an administrator" --inputbox "\nUser name (may stay empty when there is only one administrator). It gets a temporary password; two-factor authentication is turned off." 12 72 3>&1 1>&2 2>&3) || continue
        clear
        if [[ -n "$name" ]]; then reset_admin "$name"; else reset_admin; fi
        pause
        ;;
      login)
        mkdir -p "$SETTINGS_DIR"
        if [[ -e "$NO_LOGIN_STATUS" ]]; then rm -f "$NO_LOGIN_STATUS"; else : > "$NO_LOGIN_STATUS"; fi
        ;;
      exit) break ;;
    esac
  done
  clear
}
# ------------------------------------------------------------------------------------------------

name=$(basename "$0")
if [[ "$name" == console.sh ]]; then
  name=${1:-status}
  shift || true
fi
case "$name" in
  status) show_status ;;
  borgstudio) menu ;;
  shares) shares "$@" ;;
  logs) logs "$@" ;;
  reset-admin) reset_admin "$@" ;;
  *)
    echo "Unknown command $name (known: status, borgstudio, shares, logs, reset-admin)" >&2
    exit 2
    ;;
esac
