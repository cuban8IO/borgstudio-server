#!/usr/bin/env bash
# Installs or updates BorgStudio Server as a systemd service.
#
# Run as root from the unpacked archive:  sudo ./install.sh [--with-shares]
# To add shares to an installation later:  sudo /opt/borgstudio-server/install.sh --with-shares
#
# The program goes to /opt/borgstudio-server and runs as the system user "borgstudio".
# An update replaces the program files and keeps data/ and borgstudio-server.json.
#
# --with-shares (or BORGSTUDIO_WITH_SHARES=1) also sets up mounting archives and sharing them over
# SMB and NFS: FUSE, Samba, the kernel's NFS server where it can run (not in unprivileged containers),
# and the share helper – a second, small service running as root that does only that, so the server
# itself keeps running without privileges. An update keeps it.
set -euo pipefail

INSTALL_DIR=/opt/borgstudio-server
SERVICE=borgstudio-server
SHARES_SERVICE=borgstudio-server-shares
WITH_SHARES=${BORGSTUDIO_WITH_SHARES:-0}
for argument in "$@"; do
  case "$argument" in
    --with-shares) WITH_SHARES=1 ;;
    *)
      echo "Usage: $0 [--with-shares]" >&2
      exit 2
      ;;
  esac
done
# Set up before: an update keeps it.
[[ -f "/etc/systemd/system/$SHARES_SERVICE.service" ]] && WITH_SHARES=1
SERVICE_USER=borgstudio
CONFIG=borgstudio-server.json
# borg serves the repositories. The official build of the borg project is downloaded at install
# time (it is not part of the archive) and checked against these checksums.
BORG_VERSION=1.4.5
BORG_X64="borg-linux-glibc231-x86_64.tgz b6cba6b5eee19d51fbf4d89c6090dd40647b856755fffe2e26417365536f2c58 2.31"
BORG_ARM64="borg-linux-glibc235-arm64-gh.tgz 579d977d4eafd5761aee51e4a5bd3c52a5533a4391393d465324f675d14d3bd9 2.35"
SOURCE_DIR=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)

# --- Console output (same look in all BorgStudio Server scripts) -------------------------------
if [[ -t 1 && -z "${NO_COLOR:-}" ]]; then
  BOLD=$'\e[1m' RESET=$'\e[0m' GREEN=$'\e[38;5;48m' PINK=$'\e[38;5;205m'
  ORANGE=$'\e[38;5;214m' RED=$'\e[38;5;203m' GRAY=$'\e[38;5;245m' INTERACTIVE=1
else
  BOLD='' RESET='' GREEN='' PINK='' ORANGE='' RED='' GRAY='' INTERACTIVE=0
fi
LOG=$(mktemp -t borgstudio-install-XXXXXX.log)
# The log stays only when something went wrong.
cleanup() {
  local status=$?
  if [[ $status -eq 0 ]]; then rm -f "$LOG"; fi
  exit "$status"
}
trap cleanup EXIT

banner() {
  [[ -n "${BORGSTUDIO_NO_BANNER:-}" ]] && return 0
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
warn() { printf ' %s!%s %s\n' "$ORANGE" "$RESET" "$*"; }
fail() {
  printf ' %s✖%s %s\n' "$RED" "$RESET" "$*" >&2
  if [[ -s "$LOG" ]]; then
    printf '\n %sLast lines of %s:%s\n' "$GRAY" "$LOG" "$RESET" >&2
    tail -n 15 "$LOG" | sed 's/^/   /' >&2
  fi
  exit 1
}
# step <message> <command…>: runs the command quietly (output goes to $LOG), with a spinner on a terminal.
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
# step_quiet <message> <command…>: like step, but a failure is only reported (returns 1) instead of ending the script.
step_quiet() {
  local message=$1
  shift
  if "$@" >> "$LOG" 2>&1 < /dev/null; then
    ok "$message"
  else
    return 1
  fi
}

# summary <title> <label> <value> [<label> <value> …]: a box with the most important facts.
summary() {
  local title=$1 width i length rule
  shift
  local -a labels=() values=()
  while (($# >= 2)); do
    labels+=("$1")
    values+=("$2")
    shift 2
  done
  width=${#title}
  for i in "${!labels[@]}"; do
    length=$((15 + ${#values[i]}))
    ((length > width)) && width=$length
  done
  rule=$(printf '%*s' $((width + 4)) '' | sed 's/ /─/g')
  printf '\n %s╭%s╮%s\n' "$GREEN" "$rule" "$RESET"
  printf ' %s│%s  %s%s%s%*s  %s│%s\n' "$GREEN" "$RESET" "$BOLD" "$title" "$RESET" $((width - ${#title})) '' "$GREEN" "$RESET"
  printf ' %s│%*s│%s\n' "$GREEN" $((width + 4)) '' "$RESET"
  for i in "${!labels[@]}"; do
    local color=''
    [[ "${labels[i]}" == "Setup code" ]] && color="$PINK$BOLD"
    printf ' %s│%s  %s%-15s%s%s%s%s%*s  %s│%s\n' "$GREEN" "$RESET" "$GRAY" "${labels[i]}" "$RESET" \
      "$color" "${values[i]}" "$RESET" $((width - 15 - ${#values[i]})) '' "$GREEN" "$RESET"
  done
  printf ' %s╰%s╯%s\n\n' "$GREEN" "$rule" "$RESET"
}
# ------------------------------------------------------------------------------------------------

# Run from the installation itself (e.g. "install.sh --with-shares" to add shares later): the
# program stays as it is, everything around it is set up again.
IN_PLACE=0
[[ "$SOURCE_DIR" -ef "$INSTALL_DIR" ]] && IN_PLACE=1

version=$(cat "$SOURCE_DIR/VERSION" 2> /dev/null || echo "unknown")
if [[ $IN_PLACE -eq 1 ]]; then
  banner "Setting up version $version again"
else
  banner "Installing version $version"
fi

[[ $EUID -eq 0 ]] || fail "Run as root, e.g.: sudo $0"
command -v systemctl > /dev/null || fail "systemd is required"
[[ -x "$SOURCE_DIR/BorgStudio.Server" ]] || fail "Run this script from the unpacked BorgStudio Server archive"

previous=$(cat "$INSTALL_DIR/VERSION" 2> /dev/null || true)
if [[ $IN_PLACE -eq 1 ]]; then
  info "Running from $INSTALL_DIR: the program stays, data and configuration too"
elif [[ -n "$previous" ]]; then
  info "Installed: $previous – it is replaced, data and configuration stay"
fi

install_icu() {
  if command -v apt-get > /dev/null; then
    apt-get update -qq
    local icu
    icu=$(apt-cache search --names-only '^libicu[0-9]+$' | awk '{print $1}' | sort -V | tail -n 1)
    [[ -n "$icu" ]] || return 1
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends "$icu"
  elif command -v dnf > /dev/null; then
    dnf install -y -q libicu
  elif command -v zypper > /dev/null; then
    zypper --non-interactive install libicu
  else
    echo "No supported package manager; install ICU (libicu) yourself." >&2
    return 1
  fi
}

# .NET needs ICU (languages, time zones) and does not start without it; minimal systems often lack it.
if ldconfig -p 2> /dev/null | grep -q 'libicuuc\.so'; then
  ok "ICU is present"
else
  step "Installing ICU (libicu)" install_icu
fi

install_openssh() {
  if command -v apt-get > /dev/null; then
    apt-get update -qq
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends openssh-server
    # There was no SSH service before: keep the system's own one off, only BorgStudio's runs.
    systemctl disable --now ssh.service ssh.socket 2> /dev/null || true
  elif command -v dnf > /dev/null; then
    dnf install -y -q openssh-server
  elif command -v zypper > /dev/null; then
    zypper --non-interactive install openssh
  else
    echo "No supported package manager; install OpenSSH's server (sshd) yourself." >&2
    return 1
  fi
}

# The server runs its own sshd for borg, on its own port and under its own account; a system SSH
# service on port 22 stays as it is.
if [[ -x /usr/sbin/sshd ]]; then
  ok "OpenSSH server is present"
else
  step "Installing OpenSSH server (for borg)" install_openssh
fi

install_rsync() {
  if command -v apt-get > /dev/null; then
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends rsync
  elif command -v dnf > /dev/null; then
    dnf install -y -q rsync
  elif command -v zypper > /dev/null; then
    zypper --non-interactive install rsync
  else
    echo "No supported package manager; install rsync yourself." >&2
    return 1
  fi
}

# rsync moves repositories to and from external datastores (Storage Box, SSH servers).
if command -v rsync > /dev/null; then
  ok "rsync is present"
else
  step "Installing rsync (for external datastores)" install_rsync
fi

# sshd runs borg through the account's shell, so the account needs a real one. Its password stays
# locked: sshd only lets in keys BorgStudio knows, and each key can run nothing but borg.
if id -u "$SERVICE_USER" > /dev/null 2>&1; then
  if [[ "$(getent passwd "$SERVICE_USER" | cut -d: -f7)" != /bin/sh ]]; then
    step "Letting system user $SERVICE_USER run borg" usermod --shell /bin/sh "$SERVICE_USER"
  else
    ok "System user $SERVICE_USER is present"
  fi
else
  step "Creating system user $SERVICE_USER" \
    useradd --system --home-dir "$INSTALL_DIR" --no-create-home --shell /bin/sh "$SERVICE_USER"
fi

if systemctl is-active --quiet "$SERVICE"; then
  step "Stopping the running service" systemctl stop "$SERVICE"
fi
if systemctl is-active --quiet "$SHARES_SERVICE"; then
  step "Stopping the share helper" systemctl stop "$SHARES_SERVICE"
fi

copy_program() {
  mkdir -p "$INSTALL_DIR"
  # borg stays when it already has the right version; it is downloaded otherwise.
  find "$INSTALL_DIR" -mindepth 1 -maxdepth 1 ! -name data ! -name "$CONFIG" ! -name borg -exec rm -rf {} +
  (cd "$SOURCE_DIR" && tar --exclude=./data --exclude="./$CONFIG" --exclude=./borg -cf - .) | (cd "$INSTALL_DIR" && tar -xf -)
}
if [[ $IN_PLACE -eq 0 ]]; then
  step "Copying the program to $INSTALL_DIR" copy_program
fi

download() {
  if command -v curl > /dev/null; then
    curl -fsSL --retry 3 -o "$2" "$1"
  elif command -v wget > /dev/null; then
    wget -q -O "$2" "$1"
  else
    echo "Neither curl nor wget is installed." >&2
    return 1
  fi
}

install_borg() {
  local build file sum need glibc tmp
  case "$(uname -m)" in
    x86_64 | amd64) build=$BORG_X64 ;;
    aarch64 | arm64) build=$BORG_ARM64 ;;
    *)
      echo "There is no borg $BORG_VERSION build for $(uname -m)." >&2
      return 1
      ;;
  esac
  read -r file sum need <<< "$build"
  glibc=$(ldd --version 2> /dev/null | head -n 1 | grep -oE '[0-9]+\.[0-9]+$' || true)
  if [[ -z "$glibc" || "$(printf '%s\n%s\n' "$need" "$glibc" | sort -V | head -n 1)" != "$need" ]]; then
    echo "borg $BORG_VERSION needs glibc $need or newer (found: ${glibc:-unknown})." >&2
    return 1
  fi
  tmp=$(mktemp -d)
  download "https://github.com/borgbackup/borg/releases/download/$BORG_VERSION/$file" "$tmp/$file"
  echo "$sum  $tmp/$file" | sha256sum -c --quiet -
  tar -xzf "$tmp/$file" -C "$tmp"
  rm -rf "$INSTALL_DIR/borg"
  mv "$tmp/borg-dir" "$INSTALL_DIR/borg"
  rm -rf "$tmp"
  printf '%s\n' "$BORG_VERSION" > "$INSTALL_DIR/borg/VERSION"
  "$INSTALL_DIR/borg/borg.exe" --version
}
if [[ "$(cat "$INSTALL_DIR/borg/VERSION" 2> /dev/null || true)" == "$BORG_VERSION" ]]; then
  ok "borg $BORG_VERSION is present"
else
  step "Downloading borg $BORG_VERSION from the borg project" install_borg
fi

set_permissions() {
  # The program belongs to root and only root may change it, the folder itself included (tar takes
  # its owner from the archive): sshd runs it for borg logins and refuses it otherwise.
  chown root:root "$INSTALL_DIR"
  find "$INSTALL_DIR" -mindepth 1 -maxdepth 1 ! -name data ! -name "$CONFIG" -exec chown -R root:root {} +
  find "$INSTALL_DIR" -mindepth 1 -maxdepth 1 ! -name data ! -name "$CONFIG" -exec chmod -R go-w {} +
  chmod 755 "$INSTALL_DIR" "$INSTALL_DIR/BorgStudio.Server" "$INSTALL_DIR/install.sh" "$INSTALL_DIR/uninstall.sh" \
    "$INSTALL_DIR/console.sh"
  mkdir -p "$INSTALL_DIR/data"
  chown -R "$SERVICE_USER:$SERVICE_USER" "$INSTALL_DIR/data"
  chmod 700 "$INSTALL_DIR/data"
  if [[ ! -f "$INSTALL_DIR/$CONFIG" ]]; then
    cp "$SOURCE_DIR/borgstudio-server.example.json" "$INSTALL_DIR/$CONFIG"
  fi
  # May hold a certificate password: readable for the service, not for everyone.
  chown "root:$SERVICE_USER" "$INSTALL_DIR/$CONFIG"
  chmod 640 "$INSTALL_DIR/$CONFIG"
}
step "Setting up data folder and configuration" set_permissions

# The same holds for every folder above it; that is the system's business, so only a warning.
parent=$(dirname "$INSTALL_DIR")
while [[ "$parent" != / ]]; do
  read -r owner mode <<< "$(stat -c '%u %a' "$parent")"
  if [[ "$owner" != 0 || $((8#$mode & 8#022)) -ne 0 ]]; then
    warn "$parent should belong to root and be writable only by it (chown root:root, chmod go-w); otherwise borg cannot log in"
  fi
  parent=$(dirname "$parent")
done

write_service() {
  cat > "/etc/systemd/system/$SERVICE.service" << EOF
[Unit]
Description=BorgStudio Server
Documentation=https://github.com/cuban8IO/borgstudio-server
After=network-online.target
Wants=network-online.target

[Service]
Type=notify
User=$SERVICE_USER
Group=$SERVICE_USER
WorkingDirectory=$INSTALL_DIR
ExecStart=$INSTALL_DIR/BorgStudio.Server
Restart=on-failure
RestartSec=5
Environment=DOTNET_NOLOGO=1
NoNewPrivileges=true
PrivateTmp=true
# Read-only /usr, /boot and /etc; datastores can be anywhere else (e.g. /mnt, /srv).
ProtectSystem=full
ProtectHome=true

[Install]
WantedBy=multi-user.target
EOF
  systemctl daemon-reload
  systemctl enable "$SERVICE"
}
step "Setting up the systemd service $SERVICE" write_service

install_share_packages() {
  if command -v apt-get > /dev/null; then
    apt-get update -qq
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends fuse3 samba
  elif command -v dnf > /dev/null; then
    dnf install -y -q fuse3 samba
  elif command -v zypper > /dev/null; then
    zypper --non-interactive install fuse3 samba
  else
    echo "No supported package manager; install FUSE 3 and Samba yourself." >&2
    return 1
  fi
}

# BorgStudio's shares live in files of their own; smb.conf only includes them (and maps the names
# users type, "alice", to Samba's accounts, "bs_alice").
setup_samba() {
  local conf=/etc/samba/smb.conf
  mkdir -p /etc/samba/borgstudio.d
  [[ -f /etc/samba/borgstudio.conf ]] || printf '# Written by BorgStudio Server; changes are overwritten.\n' > /etc/samba/borgstudio.conf
  touch /etc/samba/borgstudio-users.map
  [[ -f "$conf" ]] || printf '[global]\n   server role = standalone server\n' > "$conf"
  if ! grep -q 'borgstudio-users.map' "$conf"; then
    if grep -qiE '^[[:space:]]*username map[[:space:]]*=' "$conf"; then
      echo "smb.conf already has a \"username map\": users log in to BorgStudio shares as bs_<name>." >&2
    else
      sed -i '0,/^\[global\]/s//[global]\n   username map = \/etc\/samba\/borgstudio-users.map/' "$conf"
    fi
  fi
  if ! grep -q 'include = /etc/samba/borgstudio.conf' "$conf"; then
    printf '\n# BorgStudio Server: shares of mounted archives (do not remove)\ninclude = /etc/samba/borgstudio.conf\n' >> "$conf"
  fi
  systemctl enable --now smbd 2> /dev/null || systemctl enable --now smb 2> /dev/null || true
  systemctl reload smbd 2> /dev/null || systemctl reload smb 2> /dev/null || true
}

# The kernel's NFS server runs on the machine itself, in VMs and in privileged containers – not in
# unprivileged ones (they map root to another user) and not in Docker.
nfs_possible() {
  local virt
  virt=$(systemd-detect-virt --container 2> /dev/null || true)
  case "$virt" in
    "" | none) return 0 ;;
    lxc) awk '$1 == 0 && $2 == 0 { found = 1 } END { exit !found }' /proc/self/uid_map ;;
    *) return 1 ;;
  esac
}

install_nfs() {
  if command -v apt-get > /dev/null; then
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends nfs-kernel-server
  elif command -v dnf > /dev/null; then
    dnf install -y -q nfs-utils
  elif command -v zypper > /dev/null; then
    zypper --non-interactive install nfs-kernel-server
  else
    echo "No supported package manager; install the NFS server yourself." >&2
    return 1
  fi
  mkdir -p /etc/exports.d
  systemctl enable --now nfs-server 2> /dev/null || systemctl enable --now nfs-kernel-server
}

write_shares_service() {
  cat > "/etc/systemd/system/$SHARES_SERVICE.service" << EOF
[Unit]
Description=BorgStudio Server share helper (mounting archives, SMB shares)
Documentation=https://github.com/cuban8IO/borgstudio-server
After=network.target
Before=$SERVICE.service

[Service]
Type=simple
WorkingDirectory=$INSTALL_DIR
ExecStart=$INSTALL_DIR/BorgStudio.Server shares-helper --data $INSTALL_DIR/data --user $SERVICE_USER
Restart=on-failure
RestartSec=5
Environment=DOTNET_NOLOGO=1
# Runs as root on purpose: it mounts and manages Samba. It only listens on a socket that just the
# service account can open, and only does that.
StateDirectory=$SHARES_SERVICE

[Install]
WantedBy=multi-user.target
EOF
  systemctl daemon-reload
  systemctl enable --now "$SHARES_SERVICE"
}

if [[ $WITH_SHARES -eq 1 ]]; then
  if [[ -e /dev/fuse ]]; then
    ok "FUSE is available"
  else
    warn "There is no /dev/fuse: archives cannot be mounted (in a Proxmox container: turn on the \"FUSE\" feature)"
  fi
  if command -v smbd > /dev/null && command -v fusermount3 > /dev/null; then
    ok "Samba and FUSE are present"
  else
    step "Installing FUSE and Samba (for mounting and sharing)" install_share_packages
  fi
  step "Setting up Samba for BorgStudio's shares" setup_samba
  if ! nfs_possible; then
    info "No NFS here: the kernel's NFS server does not run in unprivileged containers or Docker (SMB works)"
  elif [[ -e /proc/fs/nfsd/threads ]] && command -v exportfs > /dev/null; then
    mkdir -p /etc/exports.d
    ok "The NFS server is running"
  elif ! step_quiet "Installing the NFS server" install_nfs; then
    warn "The NFS server could not be started (in a privileged Proxmox container AppArmor may block it); SMB works"
  fi
  step "Setting up the share helper $SHARES_SERVICE" write_shares_service
fi

# "systemctl start" returns once the server reports it is ready (Type=notify); by then a fresh
# installation has written the setup code for the first administrator.
start_service() {
  if ! systemctl start "$SERVICE"; then
    journalctl -u "$SERVICE" -n 30 --no-pager
    return 1
  fi
}
step "Starting BorgStudio Server" start_service

# Console commands: links to console.sh, so updates bring their changes. A command of the same name
# that is not ours (on a machine that runs more than this server) stays and that link is left out.
# In /usr/bin like "update": "pct enter" starts its shell with a PATH without /usr/local/bin.
CONSOLE_COMMANDS=(borgstudio status shares logs reset-admin)
skipped=()
for name in "${CONSOLE_COMMANDS[@]}"; do
  # 0.7.0 development builds put them into /usr/local/bin.
  old=/usr/local/bin/$name
  if [[ -L "$old" && "$(readlink "$old")" == "$INSTALL_DIR/console.sh" ]]; then
    rm -f "$old"
  fi
  link=/usr/bin/$name
  if [[ -L "$link" && "$(readlink "$link")" == "$INSTALL_DIR/console.sh" ]]; then
    continue
  fi
  existing=$(command -v "$name" 2> /dev/null || true)
  if [[ -e "$link" || -L "$link" || (-n "$existing" && ! "$existing" -ef "$link") ]]; then
    skipped+=("$name")
    continue
  fi
  ln -s "$INSTALL_DIR/console.sh" "$link"
done
if [[ ${#skipped[@]} -gt 0 ]]; then
  warn "Commands left out (the name is taken): ${skipped[*]} – use $INSTALL_DIR/console.sh <command>"
fi

# The status when root opens a shell: login shells (SSH) read profile.d, "pct enter" and other
# interactive shells the system's bashrc. Shown once per session.
write_login_status() {
  cat > /etc/profile.d/borgstudio-server.sh << EOF
# BorgStudio Server: the server's status when root opens an interactive shell.
# Turned off with the menu (borgstudio) or: touch /etc/borgstudio-server/no-login-status
case \$- in
  *i*)
    if [ "\$(id -u)" = 0 ] && [ -z "\${BORGSTUDIO_STATUS_SHOWN-}" ] && [ ! -e /etc/borgstudio-server/no-login-status ] \\
      && [ -x $INSTALL_DIR/console.sh ]; then
      BORGSTUDIO_STATUS_SHOWN=1
      export BORGSTUDIO_STATUS_SHOWN
      $INSTALL_DIR/console.sh status
    fi
    ;;
esac
EOF
  local rc
  for rc in /etc/bash.bashrc /etc/bashrc; do
    if [[ -f "$rc" ]] && ! grep -q '# BorgStudio Server: status at login$' "$rc"; then
      printf '%s\n' '[ -r /etc/profile.d/borgstudio-server.sh ] && . /etc/profile.d/borgstudio-server.sh # BorgStudio Server: status at login' >> "$rc"
    fi
  done
  return 0
}
step "Setting up the console commands and the status at login" write_login_status

install_whiptail() {
  if command -v apt-get > /dev/null; then
    DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends whiptail
  elif command -v dnf > /dev/null; then
    dnf install -y -q newt
  elif command -v zypper > /dev/null; then
    zypper --non-interactive install newt
  else
    return 1
  fi
}
# The menu (borgstudio) shows its dialogs with whiptail; everything else works without it.
if ! command -v whiptail > /dev/null && ! step_quiet "Installing whiptail (for the menu)" install_whiptail; then
  warn "whiptail could not be installed: the menu \"borgstudio\" is missing, the other commands work"
fi

shares_state="off (command: shares on)"
if [[ $WITH_SHARES -eq 1 ]]; then
  shares_state="on"
fi
address=$(hostname -I 2> /dev/null | awk '{print $1}')
port=$(grep -A3 '"Https"' "$INSTALL_DIR/$CONFIG" | grep -o '"Port": *[0-9]*' | grep -o '[0-9]*$' || true)
ssh_port=$(grep -A3 '"Ssh"' "$INSTALL_DIR/$CONFIG" | grep -o '"Port": *[0-9]*' | grep -o '[0-9]*$' || true)

facts=(
  "Address" "https://${address:-$(hostname)}:${port:-8443}/"
)
if [[ -f "$INSTALL_DIR/data/setup-code.txt" ]]; then
  facts+=("Setup code" "$(cat "$INSTALL_DIR/data/setup-code.txt")")
fi
facts+=(
  "SSH for borg" "port ${ssh_port:-2222}"
  "Mount + SMB" "$shares_state"
  "Configuration" "$INSTALL_DIR/$CONFIG"
)
if [[ ${#skipped[@]} -eq 0 ]]; then
  facts+=(
    "Status + menu" "status, borgstudio (also shown when root logs in)"
    "Log" "logs (journalctl -u $SERVICE)"
    "Locked out" "reset-admin"
  )
else
  facts+=(
    "Status + menu" "$INSTALL_DIR/console.sh status, $INSTALL_DIR/console.sh borgstudio"
    "Log" "journalctl -u $SERVICE"
    "Locked out" "runuser -u $SERVICE_USER -- $INSTALL_DIR/BorgStudio.Server reset-admin"
  )
fi
facts+=("Uninstall" "$INSTALL_DIR/uninstall.sh")

if [[ -n "$previous" && "$previous" != "$version" ]]; then
  summary "BorgStudio Server updated: $previous -> $version" "${facts[@]}"
else
  summary "BorgStudio Server $version is running" "${facts[@]}"
fi

if [[ -f "$INSTALL_DIR/data/setup-code.txt" ]]; then
  info "Open the address in a browser and enter the setup code to create the first administrator."
  info "The browser warns about the self-signed certificate; upload your own under Settings."
fi
