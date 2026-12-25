#!/bin/bash
# Runs every test that needs no credentials, on a Release build. GitHub and deploy-from-workstation.sh both use it.
#
# Only the classes that call live services are named, so a new test class runs without being added here. The tests
# get an empty folder for "dotnet user-secrets": a new test that does need credentials fails instead of writing to
# the production database from a workstation that has them.
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet=${DOTNET:-dotnet}
APPDATA=$(mktemp -d); export APPDATA
trap 'rm -rf "$APPDATA"' EXIT
export DOTNET_CLI_TELEMETRY_OPTOUT=1
live='FullyQualifiedName!~NumberSearch.Tests.Integration.'
live+='&FullyQualifiedName!~NumberSearch.Tests.Functional.'
live+='&FullyQualifiedName!~NumberSearch.Tests.FunctionalIngest.'
"$dotnet" test --configuration Release --no-build NumberSearch.Tests/NumberSearch.Tests.csproj --filter "$live" "$@"
"$dotnet" test --configuration Release --no-build Messaging.Tests/Messaging.Tests.csproj --filter 'FullyQualifiedName!~Messaging.Tests.Functional.' "$@"
if [ $# = 0 ]; then
  bash deploy/test-deploy.sh
  python3 deploy/test_check_secrets.py
fi
