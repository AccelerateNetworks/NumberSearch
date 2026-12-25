#!/bin/bash
# send-changes.sh <app> <build folder> <root@host> [--keep-settings]
#
# Used by deploy-from-workstation.sh. Uploads only what differs from the running build (the website is 390 MB, mostly
# videos that never change), then runs numbersearch-deploy on the server as always.
#
# The checksum is made here, over a tar of the whole build. The server packs its copy the same way, so a missing,
# extra, renamed or damaged file gives another checksum and numbersearch-deploy refuses it before touching the app.
# An interrupted upload is kept in /var/www/.numbersearch/<app>/upload and the next run continues it.
set -euo pipefail
app=${1:?}; build=$(cd "${2:?}" && pwd); target=${3:?}; keep=0
[ "${4:-}" = --keep-settings ] && keep=1
here=$(cd "$(dirname "$0")" && pwd)
case "$app" in
  mvc) dir=NumberSearch.Mvc ;; ops) dir=NumberSearch.Ops ;; ingest) dir=NumberSearch.Ingest ;; messaging) dir=NumberSearch.Messaging ;;
  *) echo "unknown application" >&2; exit 1 ;;
esac
www=${NS_WWW:-/var/www}
upload=$www/.numbersearch/$app/upload
remote=(ssh -o StrictHostKeyChecking=yes -o "UserKnownHostsFile=$here/known_hosts" -o ServerAliveInterval=15)

# Both sides must pack exactly alike: fixed order, owner, time and modes.
pack='LC_ALL=C tar --format=gnu --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner --mode=u=rwX,go=rX --hard-dereference -cf - .'
if [ -n "$(find "$build" ! -type f ! -type d -print -quit)" ]; then echo "the build holds a link or a special file" >&2; exit 1; fi
sum=$(cd "$build" && bash -c "$pack" | sha256sum | cut -d' ' -f1)
size=$(du -sm --apparent-size "$build" | cut -f1)

# The upload, the package and the unpacked build exist at the same time. Leave 1 GB for uploads of customers.
"${remote[@]}" "$target" "set -e; umask 077; mkdir -p '$upload'; chmod 700 '$www/.numbersearch' '$upload'
  free=\$(df -m --output=avail '$www' | tail -1)
  [ \$free -gt $((size * 3 + 1024)) ] || { echo \"only \$free MB free on the server, $((size * 3 + 1024)) needed\" >&2; exit 1; }"

if "${remote[@]}" "$target" 'command -v rsync > /dev/null'; then
  # --checksum: a new build has new times on every file, so times say nothing.
  # --copy-dest: what the running build already has is copied on the server. The live folder is only read.
  rsync -rpz --checksum --delete --partial --chmod=Du=rwx,Fu+rw,go-w --copy-dest="$www/$dir" --stats \
    --rsync-path="nice -n 15 ionice -c 3 rsync" -e "${remote[*]@Q}" \
    "$build/" "$target:$upload/" | grep -E '^(Number of regular files transferred|Total file size|Total bytes sent)'
else
  echo "rsync is not installed on the server, sending the whole build ($size MB)"
  (cd "$build" && bash -c "$pack" | gzip) |
    "${remote[@]}" "$target" "rm -rf '$upload' && mkdir -m 700 '$upload' && tar -xzf - -C '$upload' --no-same-owner"
fi

script=$(base64 -w0 "$here/numbersearch-deploy")
"${remote[@]}" "$target" "set -euo pipefail; cd '$upload'
  { $pack; } | NS_KEEP_SETTINGS=$keep bash -c \"\$(echo $script | base64 -d)\" numbersearch-deploy deploy $app $sum
  cd / && rm -rf '$upload'"
