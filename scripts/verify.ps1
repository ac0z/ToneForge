#requires -Version 7.0
param([switch] $SkipBuild)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

# Each executable reports its own assertion count. A missing summary is a failure.
$suites = [ordered]@{
    'ToneForge.AppCore/Validation'        = 'TOTAL:\s*(\d+) checks passed'
    'ToneForge.ParameterEngine.Validation' = 'TOTAL:\s*(\d+) checks passed'
    'ToneForge.Effects.Validation'         = 'EFECT_REGISTRY_PEDALBOARD_OK\s+(\d+) kontrol'
    'ToneForge.Presets.Validation'         = 'Preset validation passed:\s*(\d+) checks'
    'ToneForge.PassiveReadProbe.Validation' = '(\d+) Phase 4 salt okunur probe'
    'ToneForge.Ns1.Validation'             = 'TOTAL:\s*(\d+) Phase 4\.5 NS1'
    'ToneForge.ToneDoctor.Validation'      = 'Tone Doctor validation passed:\s*(\d+) checks'
    'ToneForge.Audio.Validation'           = '(\d+) audio backend validation checks passed'
    'ToneForge.Desktop.Validation'         = 'Desktop ViewModel:\s*(\d+) checks passed'
    'ToneForge.Dsp.Validation'             = 'DSP doğrulama:\s*(\d+) test geçti'
    'ToneForge.Offline.Validation'         = 'Offline integration tests passed:\s*(\d+)'
    'ToneForge.LiveSafety.Validation'      = 'Live safety validation passed:\s*(\d+) checks'
    'ToneForge.Audio.BridgeValidation'     = 'BridgeValidation:\s*(\d+)/\1 passed'
    'ToneForge.FullDuplex.Validation'      = 'Full-duplex validation passed:\s*(\d+) checks'
    'ToneForge.RenderPump.Validation'      = 'Render pump validation passed:\s*(\d+) checks'
    'ToneForge.Replay.Validation'          = 'Replay validation passed:\s*(\d+) checks'
}

Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    if (-not $SkipBuild) {
        dotnet build ToneForge.slnx -c Release
        if ($LASTEXITCODE -ne 0) { throw "Release build failed (exit $LASTEXITCODE)." }
    }

    $total = 0
    foreach ($project in $suites.Keys) {
        $extra = @()
        if ($project -in 'ToneForge.Audio.Validation', 'ToneForge.Offline.Validation') {
            $extra = @('--', 'test')
        }
        $lines = dotnet run --project "src/$project" -c Release --no-build @extra
        $summary = [regex]::Match(($lines -join "`n"), '(?m)^' + $suites[$project])
        $count = [int] $summary.Groups[1].Value
        if ($LASTEXITCODE -ne 0 -or $count -lt 1) {
            $lines
            throw "$project failed or did not report a passing count (exit $LASTEXITCODE)."
        }
        Write-Host "PASS $project ($count checks)"
        $total += $count
    }

    # Replay a fresh simulation through both command-line entry points.
    $temp = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName()))
    $session = Join-Path $temp.FullName 'session.json'
    try {
        dotnet run --project src/ToneForge.HardwareReadProbe -c Release --no-build -- --simulate-all --include-research --output $session
        if ($LASTEXITCODE -ne 0) { throw "Simulation failed (exit $LASTEXITCODE)." }
        dotnet run --project src/ToneForge.Replay -c Release --no-build -- $session
        if ($LASTEXITCODE -ne 0) { throw "Replay failed (exit $LASTEXITCODE)." }
    }
    finally {
        [IO.File]::Delete($session)
        $temp.Delete()
    }
    dotnet run --project examples/DelayLab -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw "Delay measurement failed (exit $LASTEXITCODE)." }
    & "$PSScriptRoot/check-tools.ps1"
    Write-Host "PASS $total checks across $($suites.Count) suites plus replay, comparison and delay measurement."
}
finally {
    Pop-Location
}
