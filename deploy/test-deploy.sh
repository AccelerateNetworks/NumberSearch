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
echo '{"L":{"a.b":"x"}}' > "$t/dotted.json"
numbersearch-settings "$t/dotted.json" "$t/build/appsettings.json" "$t/dotted.env" 2>/dev/null && fail "accepted a name systemd ignores"
send messaging 2>/dev/null && fail "deployed while the unit does not read the settings file"

# Emergency mode: the live settings file is kept.
NS_KEEP_SETTINGS=1 send messaging > /dev/null
[ "$(cat "$live/Messaging.dll")" = new ] && grep -q 'se$cret' "$live/appsettings.json" || fail "emergency mode"
echo old > "$live/Messaging.dll"; touch "$t/etc/configured"

send messaging "$(printf 0%.0s {1..64})" 2>/dev/null && fail "accepted a wrong checksum"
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
echo "deploy script tests passed"
