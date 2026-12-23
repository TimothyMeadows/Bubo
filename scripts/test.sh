#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"
configuration="${1:-Release}"
mkdir -p .bubo/test-temp
export TMPDIR="$root/.bubo/test-temp"
for project in src/Bubo.Host.Tests/Bubo.Host.Tests.csproj src/runtime/proof-to-model/Tests/RuntimeTests.csproj src/runtime/model-to-animation/Tests/RuntimeTests.csproj src/runtime/model-to-action/Tests/RuntimeTests.csproj src/runtime/model-to-performance/Tests/Performance.Tests.csproj src/media/Tests/Media.Tests.csproj src/runtime/floor-plan-to-model/Tests/FloorPlan.Tests.csproj src/runtime/schematic-to-model/Tests/Schematic.Tests.csproj; do
  if [[ "$project" == src/runtime/model-to-performance/* && "$(uname -s)" == Linux ]]; then
    (
      # .NET names the Unix socket under TMPDIR, which may exceed the address limit in a deep checkout.
      performance_temp="$(mktemp -d /tmp/bubo-performance.XXXXXXXX)"
      trap 'rm -rf -- "$performance_temp"' EXIT
      TEMP="$performance_temp" TMP="$performance_temp" TMPDIR="$performance_temp" \
        dotnet run --project "$project" -c "$configuration" --no-build
    )
  else
    dotnet run --project "$project" -c "$configuration" --no-build
  fi
done
dotnet run --project src/runtime/vfx-assets/Tests/Vfx.Tests.csproj -c "$configuration" --no-build -- --cli "src/Bubo.Cli/bin/$configuration/net10.0/bubo.dll"
dotnet run --project src/runtime/image-to-splat/Tests/Splat.Tests.csproj -c "$configuration" --no-build
python3 tests/test-splat-cli.py --cli "src/Bubo.Cli/bin/$configuration/net10.0/bubo.dll"
python3 -I -B tests/test-splat-worker.py
python3 -I -B tests/test-splat-provision.py
python3 scripts/audit-resources.py
python3 tests/test-cli-contract.py --cli "src/Bubo.Cli/bin/$configuration/net10.0/bubo.dll"
python3 tests/test-performance-cli.py --cli "src/Bubo.Cli/bin/$configuration/net10.0/bubo.dll"
python3 -I -B tests/test-performance-timed-visemes.py
python3 -B tests/test-performance-native-integration.py --self-test
python3 -B tests/test-performance-live-qualification.py --self-test
python3 -B tests/test-performance-live-device.py --self-test
python3 -B tests/test-performance-live-browser.py --self-test
python3 -B tests/test-performance-waveout.py
python3 tests/test-performance-blender.py --cpu-only
python3 -B tests/test-motion-morph.py
python3 -B tests/test-performance-contact-qa.py
python3 -I -B tests/test-performance-gnm.py
python3 -B tests/test-performance-native-curves.py
python3 -B tests/test-performance-godot-staging.py
python3 -B tests/test-performance-unity-staging.py
python3 -B tests/test-performance-unreal-staging.py
python3 -B tests/test-performance-unreal-player-staging.py
if command -v node >/dev/null 2>&1; then
  node tests/test-performance-live-browser.mjs --self-test
  node tests/test-performance-web-adapters.mjs
  node --test tests/test-performance-phaser-atlas.mjs
  node tests/test-performance-review-preview.mjs
  node --test tests/test-performance-web-browser-input.mjs tests/test-performance-web-browser-lifecycle.mjs tests/test-performance-contact-job.mjs
fi
python3 tests/test-floor-plan-authoring.py
python3 tests/test-floor-plan-export-geometry.py
python3 tests/test-floor-plan-export-blender.py
python3 tests/test-floor-plan-cli.py --cli "src/Bubo.Cli/bin/$configuration/net10.0/bubo.dll"
python3 tests/test-schematic-cli.py --cli "src/Bubo.Cli/bin/$configuration/net10.0/bubo.dll"
python3 -B tests/test-schematic-parts-admission.py
python3 -B tests/test-schematic-assembly-admission.py
python3 -B tests/test-schematic-export-admission.py
python3 tests/test-media-provision.py
python3 tests/test-music-worker.py
python3 tests/test-voice-worker.py
