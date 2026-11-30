#!/bin/sh
# Starts BorgStudio Server in the container.
#
# Started as root (the default): Samba and the share helper start first – the helper mounts archives
# and manages BorgStudio's SMB shares; mounting needs /dev/fuse and SYS_ADMIN, see compose.yaml – and
# the server itself then runs as the unprivileged user "app". Started as another user (docker run
# --user …), only the server runs, without mounting and shares.
set -eu

if [ "$(id -u)" != 0 ]; then
  exec /app/BorgStudio.Server "$@"
fi

# Volumes may come with root as owner.
chown app:app /app/data

mkdir -p /run/samba /var/lib/borgstudio-server-shares
smbd --foreground --no-process-group > /dev/null 2>&1 &
/app/BorgStudio.Server shares-helper --data /app/data --user app &

# The server finds the helper when it is listening; it checks again later anyway.
for _ in 1 2 3 4 5 6 7 8 9 10; do
  [ -S /run/borgstudio-server-shares/shares.sock ] && break
  sleep 0.5
done

exec setpriv --reuid=app --regid=app --init-groups --inh-caps=-all --bounding-set=-all /app/BorgStudio.Server "$@"
