#!/usr/bin/env bash
# Builds N.I.N.A.'s own PHD2 client for nina.py, from N.I.N.A.'s own files, which are fetched and used as they are (they are
# under the MPL-2.0). Needs git and the .NET SDK.
#
#   tests/e2e/nina/build.sh <folder>      # makes <folder>/3.2/nina-client.dll and <folder>/3.3/nina-client.dll
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$1"
out="$(cd "$1" && pwd)"

# The two differ in what the proxy goes by: the release opens a connection for every request, beside one that it only
# listens on, and the nightlies have one for everything.
commits=(
  "3.2 2393eae581145ed5b8114bf07c48ca2580540fd5" # the release 3.2.0.9001
  "3.3 217bd4c91c3a87a5ea3bbce76006c3bccbc66912" # a nightly of December 2026
)

for entry in "${commits[@]}"; do
  read -r version commit <<<"$entry"
  source="$out/$version-source"
  rm -rf "$source"
  git init -q "$source"
  git -C "$source" sparse-checkout set --no-cone \
    NINA.Equipment/Equipment/MyGuider/PHD2/ NINA.Equipment/Equipment/MyGuider/LockPosition.cs \
    NINA.Equipment/Interfaces/IDevice.cs NINA.Equipment/Interfaces/IGuider.cs \
    NINA.Core/Interfaces/IGuideEvent.cs NINA.Core/Interfaces/IGuideStep.cs \
    NINA.Core/Utility/BaseINPC.cs NINA.Core/Utility/DnsHelper.cs \
    NINA.Astrometry/SiderealShiftTrackingRate.cs
  git -C "$source" fetch -q --depth 1 --filter=blob:none https://github.com/isbeorn/nina.git "$commit"
  git -C "$source" -c advice.detachedHead=false checkout -q FETCH_HEAD
  dotnet build "$here/nina-client.csproj" -c Release --artifacts-path "$out/$version-build" -o "$out/$version" -p:NinaSource="$source" -v quiet -nologo
done
