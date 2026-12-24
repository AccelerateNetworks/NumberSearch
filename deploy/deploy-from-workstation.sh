#!/bin/bash
# deploy-from-workstation.sh <mvc|ops|ingest|messaging> [--keep-settings]
#
# Deploys the current commit without GitHub or Azure, as root over SSH, for an emergency fix. It builds a clean
# copy of HEAD, runs the same tests and secret checks as GitHub, and uses the same server script (sent along,
# nothing has to be installed). Set DOTNET when the .NET 11 SDK is not the default dotnet.
#
# --keep-settings: for a server that has no /etc/numbersearch/<app>.env yet. Keeps the live appsettings.json;
#   settings that are new in this commit must then be added to that file by hand.
set -euo pipefail
app=${1:-}; keep=0
[ "${2:-}" = --keep-settings ] && keep=1
case "$app" in
  mvc) dir=NumberSearch.Mvc; host=acceleratenetworks.com ;;
  ops) dir=NumberSearch.Ops; host=acceleratenetworks.com ;;
  ingest) dir=NumberSearch.Ingest; host=acceleratenetworks.com ;;
  messaging) dir=Messaging; host=sms.callpipe.com ;;
  *) sed -n '2,10s/^# \{0,1\}//p' "$0"; exit 1 ;;
esac
dotnet=${DOTNET:-dotnet}
root=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
work=$(mktemp -d "${TMPDIR:-$HOME}/numbersearch-deploy.XXXXXX")
trap 'cd /; git -C "$root" worktree remove --force "$work/src" 2>/dev/null; rm -rf "$work"' EXIT
[ -z "$(git -C "$root" status --porcelain)" ] || echo "Uncommitted changes are not part of this deployment."
git -C "$root" worktree add --quiet --detach "$work/src" HEAD
cd "$work/src"
python3 deploy/check_secrets.py source
"$dotnet" build --configuration Release -v quiet
"$dotnet" test --configuration Release --no-build Messaging.Tests/Messaging.Tests.csproj --filter 'FullyQualifiedName!~Functional'
"$dotnet" test --configuration Release --no-build NumberSearch.Tests/NumberSearch.Tests.csproj --filter 'FullyQualifiedName~Unit'
python3 deploy/check_secrets.py package "$dir/bin/Release/net11.0"
tar -C "$dir/bin/Release/net11.0" -czf "$work/package.tar.gz" .
sum=$(sha256sum "$work/package.tar.gz" | cut -d' ' -f1)
echo "About to deploy $(git log -1 --format='%h %s') as $app to $host (keep live settings: $keep)."
read -r -p "Type $app to go on: " answer
[ "$answer" = "$app" ] || { echo "Stopped."; exit 1; }
script=$(base64 -w0 deploy/numbersearch-deploy)
ssh -o StrictHostKeyChecking=yes -o UserKnownHostsFile=deploy/known_hosts "root@$host" \
  "NS_KEEP_SETTINGS=$keep bash -c \"\$(echo $script | base64 -d)\" numbersearch-deploy deploy $app $sum" < "$work/package.tar.gz"
