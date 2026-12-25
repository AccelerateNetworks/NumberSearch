#!/bin/bash
# Exercises the server scripts on a scratch folder with a fake systemctl and curl.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
mkdir -p "$t/bin" "$t/www/NumberSearch.Messaging" "$t/etc" "$t/build"
cp "$here/numbersearch-deploy" "$here/numbersearch-settings" "$t/bin/"; chmod +x "$t/bin/"*
cat > "$t/bin/systemctl" <<'S'
#!/bin/bash
# The unit reads its settings file once it has been configured.
if [ "$1" = show ] && [ -e "$NS_ETC/configured" ]; then echo "$NS_ETC/messaging.env (ignore_errors=no)"; fi
S
cat > "$t/bin/curl" <<'S'
#!/bin/bash
# Healthy unless the running build is marked as broken.
if [ -e "$NS_WWW/NumberSearch.Messaging/broken" ]; then printf 000; exit 7; fi
printf 404
S
chmod +x "$t/bin/"*
export PATH="$t/bin:$PATH" NS_WWW="$t/www" NS_ETC="$t/etc" NS_TRIES=1
live=$t/www/NumberSearch.Messaging
fail() { echo "FAIL: $*"; exit 1; }
send() { tar -C "$t/build" -czf "$t/p.tgz" .; numbersearch-deploy deploy "$1" "${2:-$(sha256sum < "$t/p.tgz" | cut -d' ' -f1)}" < "$t/p.tgz"; }
setting() { python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["ConnectionStrings"][sys.argv[2]])' "$live/appsettings.json" "$1"; }

echo old > "$live/Messaging.dll"; echo mms > "$live/a part-1.jpg"; echo log > "$live/log20260101.txt"
printf '%s' '{"ConnectionStrings":{"A":"se$cret\\1","B":"default","C":"it'"'"'s \"$x\""},"N":{"I":5,"F":true}}' > "$live/appsettings.json"
printf '\xef\xbb\xbf{"ConnectionStrings":{"A":"","B":"default","C":""},"N":{"I":5,"F":false}}' > "$t/build/appsettings.json"
echo new > "$t/build/Messaging.dll"

send mvc 2>/dev/null && fail "deployed an app that does not run here"
send messaging 2>/dev/null && fail "deployed without a settings file"
out=$(numbersearch-settings "$live/appsettings.json" "$t/build/appsettings.json" "$t/etc/messaging.env")
[ "$out" = $'saved ConnectionStrings__A\nsaved ConnectionStrings__C\nsaved N__F' ] || fail "settings printed: $out"
[ "$(stat -c %a "$t/etc/messaging.env")" = 600 ] || fail "settings file mode"
cmp -s "$t/etc/messaging.env" - <<'S' || fail "settings file content"
ConnectionStrings__A='se$cret\1'
ConnectionStrings__C="it's \"\$x\""
N__F='true'
S
out=$(numbersearch-settings check "$live/appsettings.json" "$t/build/appsettings.json" 2>&1) && fail "check passed without the settings"
[ "$out" = $'DIFFERENT ConnectionStrings__A\nDIFFERENT ConnectionStrings__C\nDIFFERENT N__F' ] || fail "check printed: $out"
(ConnectionStrings__A='se$cret\1' ConnectionStrings__C="it's \"\$x\"" N__F=true numbersearch-settings check "$live/appsettings.json" "$t/build/appsettings.json") > /dev/null || fail "check refused the right settings"
echo '{"L":{"a.b":"x"}}' > "$t/dotted.json"
numbersearch-settings "$t/dotted.json" "$t/build/appsettings.json" "$t/dotted.env" 2>/dev/null && fail "accepted a name systemd ignores"
send messaging 2>/dev/null && fail "deployed while the unit does not read the settings file"

# Emergency mode: the live settings file is kept.
NS_KEEP_SETTINGS=1 send messaging > /dev/null
[ "$(cat "$live/Messaging.dll")" = new ] && grep -q 'se$cret' "$live/appsettings.json" || fail "emergency mode"
echo old > "$live/Messaging.dll"; touch "$t/etc/configured"

send messaging "$(printf 0%.0s {1..64})" > /dev/null 2>&1 && fail "accepted a wrong checksum"
[ "$(cat "$live/Messaging.dll")" = old ] || fail "a refused package changed the live build"

send messaging > /dev/null
[ "$(cat "$live/Messaging.dll")" = new ] || fail "new build not live"
[ "$(cat "$live/a part-1.jpg")" = mms ] && [ -f "$live/log20260101.txt" ] || fail "runtime files lost"
cmp -s "$live/appsettings.json" "$t/build/appsettings.json" || fail "the build's own settings file was changed"

echo worse > "$t/build/Messaging.dll"; touch "$t/build/broken"
send messaging > /dev/null 2>&1 && fail "a broken build was reported as deployed"
[ "$(cat "$live/Messaging.dll")" = new ] && [ -f "$live/a part-1.jpg" ] || fail "automatic rollback"

rm "$t/build/broken"; echo newer > "$t/build/Messaging.dll"; send messaging > /dev/null
numbersearch-deploy rollback messaging > /dev/null
[ "$(cat "$live/Messaging.dll")" = new ] && [ -f "$live/a part-1.jpg" ] || fail "manual rollback"

# Many files, so that the bad entry is found long before the end of the list.
mkdir "$t/build/many"; (cd "$t/build/many" && seq 1 20000 | xargs touch)
ln -s /etc/passwd "$t/build/0link"
out=$(send messaging 2>&1) && fail "accepted a link"
[[ $out == *"other than files"* ]] || fail "link refused for another reason: $out"
rm "$t/build/0link"
tar -C "$t/build" --transform 's,^\./Messaging.dll$,../x,' -czf "$t/p.tgz" ./Messaging.dll ./many
out=$(numbersearch-deploy deploy messaging "$(sha256sum < "$t/p.tgz" | cut -d' ' -f1)" < "$t/p.tgz" 2>&1) && fail "accepted an unsafe path"
[[ $out == *"unsafe path"* ]] || fail "path refused for another reason: $out"
[ "$(cat "$live/Messaging.dll")" = new ] || fail "a refused package changed the live build"

for bad in "" "id" "deploy mvc x" "rollback mvc; id" $'rollback mvc\nid' "deploy ../x $(printf 0%.0s {1..64})"; do
  SSH_ORIGINAL_COMMAND=$bad bash "$here/numbersearch-gate" 2>/dev/null && fail "gate let through: $bad"
done

# send-changes.sh, with a fake ssh that runs the command here. rsync still talks to a second rsync, as over ssh.
cat > "$t/bin/ssh" <<'S'
#!/bin/bash
user=
while [[ $1 == -* ]]; do [ "$1" != -l ] || user=$2@; shift 2; done
echo "$user$1" >> "$NS_ETC/hosts"; shift
[ ! -e "$NS_ETC/no-rsync" ] || [ "$*" != "command -v rsync > /dev/null" ] || exit 1
exec bash -c "$*"
S
chmod +x "$t/bin/ssh"
upload=$t/www/.numbersearch/messaging/upload
listing() { (cd "$1" && find . -type f ! -name 'log*' ! -name '*part-*' -exec sha256sum {} + | sort -k2); }
sent() { sed -n 's/^Total bytes sent: //p' <<<"$out" | tr -d ,; }
changes() { bash "$here/send-changes.sh" messaging "$t/build" root@test "$@" 2>&1; }

rm -rf "$t/build/many"; mkdir -p "$t/build/www root"
head -c 3000000 /dev/urandom > "$t/build/www root/video 1.mp4"
head -c 2000000 /dev/urandom > "$t/build/big.dll"
echo first > "$t/build/Messaging.dll"; echo gone > "$t/build/removed.js"
out=$(changes) || fail "first upload: $out"
[ "$(sent)" -gt 4900000 ] || fail "the first upload should send everything, sent $(sent)"

# A new build: new times everywhere, one small change in a large file, one new file, one file gone.
rm "$t/build/removed.js"; echo second > "$t/build/Messaging.dll"; echo new > "$t/build/www root/new file.js"
printf 'changed' | dd of="$t/build/big.dll" bs=1 seek=1000000 conv=notrunc status=none
find "$t/build" -exec touch -d '2001-01-01' {} +
# NuGet files carry an execute bit that the running build may not have. Modes are part of the checksum.
chmod 764 "$t/build/www root/video 1.mp4"; chmod 600 "$live/www root/video 1.mp4"
out=$(changes) || fail "second upload: $out"
[ "$(sent)" -lt 100000 ] || fail "unchanged data was sent again: $(sent) bytes"
[ "$(listing "$t/build")" = "$(listing "$live")" ] || fail "the live build is not the build that was sent"
[ -f "$live/a part-1.jpg" ] && [ -f "$live/log20260101.txt" ] || fail "runtime files lost after send-changes"
[ ! -e "$upload" ] || fail "the upload folder was left behind"
[ "$(stat -c %a "$live") $(stat -c %a "$live/www root/new file.js")" = "755 644" ] || fail "modes after send-changes"
[ "$(stat -c %a "$live/www root/video 1.mp4")" = 755 ] || fail "execute bit after send-changes"

# A file that is damaged, added or lost on the server must stop the deployment.
echo third > "$t/build/Messaging.dll"
for damage in 'printf X >> big.dll' 'touch extra.dll' 'rm "www root/new file.js"'; do
  cat > "$t/bin/rsync" <<S
#!/bin/bash
$(command -v rsync) "\$@" || exit
case " \$* " in *" --server "*) ;; *) cd "$upload" && $damage ;; esac
S
  chmod +x "$t/bin/rsync"
  out=$(changes) && fail "accepted a damaged upload: $damage"
  rm "$t/bin/rsync"; hash -r
  [[ $out == *"checksum does not match"* ]] || fail "damage refused for another reason: $out"
  [ "$(cat "$live/Messaging.dll")" = second ] || fail "a damaged upload changed the live build"
done
[ -d "$upload" ] || fail "the refused upload was not kept for the next try"
out=$(changes) || fail "continuing after a refused upload: $out"
[ "$(cat "$live/Messaging.dll")" = third ] || fail "the continued upload is not live"

# Emergency mode and a server without rsync.
echo '{"ConnectionStrings":{"A":"kept"}}' > "$live/appsettings.json"; echo fourth > "$t/build/Messaging.dll"
touch "$t/etc/no-rsync"
out=$(changes --keep-settings) || fail "upload without rsync: $out"
[[ $out == *"sending the whole build"* ]] || fail "did not notice that rsync is missing"
[ "$(cat "$live/Messaging.dll")" = fourth ] && [ "$(setting A)" = kept ] || fail "keep settings with send-changes"
[ -f "$live/a part-1.jpg" ] || fail "runtime files lost without rsync"
[ "$(sort -u "$t/etc/hosts")" = root@test ] || fail "used another host"

# A link in the build, and a full disk.
ln -s /etc/passwd "$t/build/link"; changes > /dev/null && fail "accepted a build with a link"; rm "$t/build/link"
printf '#!/bin/bash\necho Avail; echo 1000\n' > "$t/bin/df"; chmod +x "$t/bin/df"
out=$(changes) && fail "ignored a full disk"
[[ $out == *"MB free"* ]] || fail "full disk refused for another reason: $out"

echo "deploy script tests passed"
