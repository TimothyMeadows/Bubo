param([ValidateSet('Debug','Release')][string]$Configuration='Release')
$ErrorActionPreference='Stop'
$buboRepositoryRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$buboFixtureRoot=Join-Path $buboRepositoryRoot '.bubo/test-temp'
New-Item -ItemType Directory -Force -Path $buboFixtureRoot | Out-Null
$buboPreviousTemp=$env:TEMP; $buboPreviousTmp=$env:TMP
$env:TEMP=$buboFixtureRoot; $env:TMP=$buboFixtureRoot
Push-Location $buboRepositoryRoot
try {
    foreach ($buboTestProject in @('src/Bubo.Host.Tests/Bubo.Host.Tests.csproj','src/runtime/proof-to-model/Tests/RuntimeTests.csproj','src/runtime/model-to-animation/Tests/RuntimeTests.csproj','src/runtime/model-to-action/Tests/RuntimeTests.csproj','src/runtime/model-to-performance/Tests/Performance.Tests.csproj','src/media/Tests/Media.Tests.csproj','src/runtime/floor-plan-to-model/Tests/FloorPlan.Tests.csproj','src/runtime/schematic-to-model/Tests/Schematic.Tests.csproj')) {
        dotnet run --project $buboTestProject --configuration $Configuration --no-build
        if ($LASTEXITCODE -ne 0) { throw "Tests failed: $buboTestProject" }
    }
    dotnet run --project src/runtime/vfx-assets/Tests/Vfx.Tests.csproj --configuration $Configuration --no-build -- --cli "src/Bubo.Cli/bin/$Configuration/net10.0/bubo.dll"
    if ($LASTEXITCODE -ne 0) { throw 'VFX contract/dependency checks failed.' }
    dotnet run --project src/runtime/image-to-splat/Tests/Splat.Tests.csproj --configuration $Configuration --no-build
    if ($LASTEXITCODE -ne 0) { throw 'Gaussian contract/parser checks failed.' }
    python -X utf8 tests/test-splat-cli.py --cli "src/Bubo.Cli/bin/$Configuration/net10.0/bubo.dll"
    if ($LASTEXITCODE -ne 0) { throw 'Gaussian public CLI checks failed.' }
    python -I -B tests/test-splat-worker.py
    if ($LASTEXITCODE -ne 0) { throw 'Fixed splat worker CPU checks failed.' }
    python -I -B tests/test-splat-provision.py
    if ($LASTEXITCODE -ne 0) { throw 'Splat provision CPU checks failed.' }
    python -X utf8 scripts/audit-resources.py
    if ($LASTEXITCODE -ne 0) { throw 'Resource audit failed.' }
    python -X utf8 tests/test-cli-contract.py --cli "src/Bubo.Cli/bin/$Configuration/net10.0/bubo.dll"
    if ($LASTEXITCODE -ne 0) { throw 'Public CLI contract checks failed.' }
    python -X utf8 tests/test-performance-cli.py --cli "src/Bubo.Cli/bin/$Configuration/net10.0/bubo.dll"
    if ($LASTEXITCODE -ne 0) { throw 'Protected facial performance contract checks failed.' }
    python -I -B tests/test-performance-timed-visemes.py
    if ($LASTEXITCODE -ne 0) { throw 'Timed-viseme authoring checks failed.' }
    python -B -X utf8 tests/test-performance-native-integration.py --self-test
    if ($LASTEXITCODE -ne 0) { throw 'Native performance qualification evidence checks failed.' }
    python -B -X utf8 tests/test-performance-live-qualification.py --self-test
    if ($LASTEXITCODE -ne 0) { throw 'Native live qualification harness checks failed.' }
    python -B -X utf8 tests/test-performance-live-device.py --self-test
    if ($LASTEXITCODE -ne 0) { throw 'Buffered playback device fixture checks failed.' }
    python -B -X utf8 tests/test-performance-live-browser.py --self-test
    if ($LASTEXITCODE -ne 0) { throw 'Buffered browser playback fixture checks failed.' }
    python -B -X utf8 tests/test-performance-waveout.py
    if ($LASTEXITCODE -ne 0) { throw 'Windows playback adapter checks failed.' }
    python -X utf8 tests/test-performance-blender.py --cpu-only
    if ($LASTEXITCODE -ne 0) { throw 'Facial GLB contract checks failed.' }
    python -B -X utf8 tests/test-motion-morph.py
    if ($LASTEXITCODE -ne 0) { throw 'Mixed motion morph contract checks failed.' }
    python -B -X utf8 tests/test-performance-contact-qa.py
    if ($LASTEXITCODE -ne 0) { throw 'Facial contact QA checks failed.' }
    python -I -B tests/test-performance-gnm.py
    if ($LASTEXITCODE -ne 0) { throw 'GNM facial-track fixture checks failed.' }
    python -B -X utf8 tests/test-performance-native-curves.py
    if ($LASTEXITCODE -ne 0) { throw 'Native-engine curve handoff checks failed.' }
    python -B -X utf8 tests/test-performance-godot-staging.py
    if ($LASTEXITCODE -ne 0) { throw 'Godot performance package staging checks failed.' }
    python -B -X utf8 tests/test-performance-unity-staging.py
    if ($LASTEXITCODE -ne 0) { throw 'Unity performance package staging checks failed.' }
    python -B -X utf8 tests/test-performance-unreal-staging.py
    if ($LASTEXITCODE -ne 0) { throw 'Unreal performance package staging checks failed.' }
    python -B -X utf8 tests/test-performance-unreal-player-staging.py
    if ($LASTEXITCODE -ne 0) { throw 'Unreal cooked-player staging checks failed.' }
    if (Get-Command node -ErrorAction SilentlyContinue) {
        node tests/test-performance-live-browser.mjs --self-test
        if ($LASTEXITCODE -ne 0) { throw 'Live browser pipe framing checks failed.' }
        node tests/test-performance-web-adapters.mjs
        if ($LASTEXITCODE -ne 0) { throw 'Facial playback adapter checks failed.' }
        node --test tests/test-performance-phaser-atlas.mjs
        if ($LASTEXITCODE -ne 0) { throw 'Phaser atlas bake checks failed.' }
        node tests/test-performance-review-preview.mjs
        if ($LASTEXITCODE -ne 0) { throw 'Facial review preview checks failed.' }
        node --test tests/test-performance-web-browser-input.mjs tests/test-performance-web-browser-lifecycle.mjs tests/test-performance-contact-job.mjs
        if ($LASTEXITCODE -ne 0) { throw 'Facial browser fixture input and lifecycle checks failed.' }
    }
    python -X utf8 tests/test-floor-plan-authoring.py
    if ($LASTEXITCODE -ne 0) { throw 'Floor-plan fixed authoring admission checks failed.' }
    python -X utf8 tests/test-floor-plan-export-geometry.py
    if ($LASTEXITCODE -ne 0) { throw 'Floor-plan portable geometry checks failed.' }
    python -X utf8 tests/test-floor-plan-export-blender.py
    if ($LASTEXITCODE -ne 0) { throw 'Floor-plan fixed export admission checks failed.' }
    python -X utf8 tests/test-floor-plan-cli.py --cli "src/Bubo.Cli/bin/$Configuration/net10.0/bubo.dll"
    if ($LASTEXITCODE -ne 0) { throw 'Floor-plan public CLI contract checks failed.' }
    python -X utf8 tests/test-schematic-cli.py --cli "src/Bubo.Cli/bin/$Configuration/net10.0/bubo.dll"
    if ($LASTEXITCODE -ne 0) { throw 'Schematic public CLI contract checks failed.' }
    python -B -X utf8 tests/test-schematic-parts-admission.py
    if ($LASTEXITCODE -ne 0) { throw 'Schematic fixed part bundle admission checks failed.' }
    python -B -X utf8 tests/test-schematic-assembly-admission.py
    if ($LASTEXITCODE -ne 0) { throw 'Schematic fixed assembly bundle admission checks failed.' }
    python -B -X utf8 tests/test-schematic-export-admission.py
    if ($LASTEXITCODE -ne 0) { throw 'Schematic portable export admission checks failed.' }
    python -X utf8 tests/test-media-provision.py
    if ($LASTEXITCODE -ne 0) { throw 'Fixed media provisioning contract checks failed.' }
    python -X utf8 tests/test-music-worker.py
    if ($LASTEXITCODE -ne 0) { throw 'Fixed music worker contract checks failed.' }
    python -X utf8 tests/test-voice-worker.py
    if ($LASTEXITCODE -ne 0) { throw 'Fixed voice worker contract checks failed.' }
} finally { Pop-Location; $env:TEMP=$buboPreviousTemp; $env:TMP=$buboPreviousTmp }
