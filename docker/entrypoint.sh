#!/bin/bash
# Runs as root at every start, before anything else does. Checks the user IDs, repairs rights, and hands over to
# the manager, which is not root.
set -euo pipefail

spt=/opt/spt
data=/data

fail() {
  echo "$1" >&2
  exit 1
}

check_id() { # name, value
  if ! [[ $2 =~ ^[1-9][0-9]{0,9}$ ]] || (( $2 > 2147483647 )); then
    fail "$1 must be a plain number above 0, such as 1000. SPT never runs as root."
  fi
  local user
  for user in manager spt-signal; do
    if [[ $2 == "$(id -u "$user")" || $2 == "$(id -g "$user")" ]]; then
      fail "$1 cannot be $2, because the manager itself uses that number. Choose another one."
    fi
  done
}

# What the manager and the updater share. The manager can only write in the inner folder, and SPT's mods nowhere.
updater=${UPDATER_DIR:-}
if [[ -n $updater ]]; then
  install -d -o root -g root -m 0755 "$updater"
  install -d -o manager -g manager -m 0700 "$updater/in"
fi

# The updater is this image in a container of its own. It controls Docker, so it stays root.
if [[ ${1:-} == updater ]]; then
  exec dotnet Manager.Web.dll updater
fi

PUID=${PUID:-1000}
PGID=${PGID:-1000}
check_id PUID "$PUID"
check_id PGID "$PGID"

# For spt-ctl. An earlier start may have left its files here.
rm -f /run/spt.env /run/spt.pid
printf 'PUID=%s\nPGID=%s\n' "$PUID" "$PGID" >/run/spt.env

# SPT's mods can write to /opt/spt, so a folder there may have been swapped for a link to anywhere.
for folder in "$spt/user" "$spt/SPT_Data" "$spt/SPT_Data/configs"; do
  if [[ -L $folder || ! -d $folder ]]; then
    fail "$folder is not a normal folder any more. Make the container again: docker compose up -d --force-recreate"
  fi
done

chown manager:manager "$data"
chmod 0700 "$data"

# The client mods, for server mods that send them to players. SPT's user can read them and not change them.
served=${SERVED_CLIENT_DIR:-}
if [[ -n $served ]]; then
  install -d -o manager -g manager -m 0755 "$served"
fi

# What an undo set aside and the manager could not delete. While change.json exists, the undo is not finished and
# may need it. The names are those of BackupService.
if [[ ! -e $data/change.json && ! -L $data/change.json && -d $spt/user/mods && ! -L $spt/user/mods ]]; then
  find -P "$spt/user" -mindepth 1 -maxdepth 1 -regextype posix-extended \
    -regex '.*/mods\.(old|restore)-[0-9a-f]{32}' -exec rm -rf -- {} + ||
    echo "Some folders left by an undo could not be deleted from data/spt." >&2
fi

# The manager and SPT share the group, so both can change what the other one made. New files get the group from
# their folder (setgid). SPT makes a patched copy of its own program in /opt/spt.
chgrp "$PGID" "$spt"
chmod g+rwxs "$spt"

# Only names with wrong rights are touched, so this is quick. Mods can put anything here: links and special files
# are left out by their type, and files with a second name (hard links) because that one may be somewhere else.
# A name that cannot be repaired, such as one that is too long, must not keep the others from it. So both passes always
# run, and "+" makes find go on to chmod when chgrp has failed for some.
repaired=yes
find -P "$spt/user" "$spt/SPT_Data/configs" -type d \( ! -gid "$PGID" -o ! -perm -2070 \) \
  -exec chgrp -h "$PGID" {} + -exec chmod g+rwxs {} + 2>/dev/null || repaired=no
find -P "$spt/user" "$spt/SPT_Data/configs" -type f -links 1 \( ! -gid "$PGID" -o ! -perm -060 \) \
  -exec chgrp -h "$PGID" {} + -exec chmod g+rw {} + 2>/dev/null || repaired=no
if [[ $repaired == no ]]; then
  echo "Some rights in data/spt could not be repaired. SPT or the manager may fail to change those files." >&2
fi

umask 002
exec gosu "manager:$PGID" dotnet Manager.Web.dll
