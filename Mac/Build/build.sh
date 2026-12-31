#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false
if [[ "$#" -gt 1 ]] || [[ "$#" == 1 && "$1" != --offline ]]; then
    echo "Usage: $0 [--offline]" >&2
    exit 2
fi
if [[ "${1:-}" == --offline ]]; then
    mkdir -p out/empty
    dotnet restore CommShareMac.slnx --locked-mode --source "$PWD/out/empty" -p:NuGetAudit=false
else
    dotnet restore CommShareMac.slnx --locked-mode
fi
dotnet build CommShareMac.slnx --no-restore -c Release
if [[ "$(uname -s)" == Darwin || -n "${CS_OBJC_ROOT:-}" ]]; then
    Build/test-bluetooth.sh "$PWD/Tests/bin/Release/net10.0/CommShare.Tests.dll"
fi
dotnet Tests/bin/Release/net10.0/CommShare.Tests.dll
if [[ "${CS_LOCAL_PAIR_TEST:-0}" == 1 ]]; then
    dotnet Tests/bin/Release/net10.0/CommShare.Tests.dll Integration
fi
if [[ "${CS_ISOLATED_TEST:-0}" == 1 ]]; then
    Build/test-isolated.sh
fi
dotnet UiTests/bin/Release/net10.0/CommShare.UiTests.dll "$PWD/out/screens"
dotnet publish App -r osx-arm64 -c Release --self-contained true --no-restore \
    -p:PublishSingleFile=true -p:PublishReadyToRun=false -p:DebugType=None -p:DebugSymbols=false \
    -o "$PWD/out/publish"
python3 Build/package.py
