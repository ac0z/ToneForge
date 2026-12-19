#requires -Version 7.0
# Exercise the public command lines, including expected non-zero exit codes.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$compare = Join-Path $root 'src/ToneForge.Compare/bin/Release/net10.0-windows/ToneForge.Compare.dll'
$replay = Join-Path $root 'src/ToneForge.Replay/bin/Release/net10.0-windows/ToneForge.Replay.dll'
$before = Join-Path $root 'examples/rhythm.json'
$after = Join-Path $root 'examples/lead.json'
$sweep = Join-Path $root 'examples/simulation-sweep.json'
$original = Get-FileHash -LiteralPath $before, $after, $sweep
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName()))
$document = Join-Path $work.FullName 'copy.json'
$report = Join-Path $work.FullName 'report.html'

function Invoke-CheckedTool([int]$Expected, [string]$Tool, [string[]]$Arguments) {
    $output = dotnet $Tool @Arguments 2>&1
    if ($LASTEXITCODE -ne $Expected) {
        throw "Expected exit $Expected, got $LASTEXITCODE from $Tool. $output"
    }
    return $output -join "`n"
}

try {
    $table = Invoke-CheckedTool 0 $compare @($before, $after)
    if ($table -notmatch 'DelayTime\s+342\s+468\s+Changed' -or
        $table -notmatch 'DelayFeedback\s+0\s+-\s+Removed' -or
        $table -notmatch 'PanelGain\s+42\s+42\s+Unchanged' -or
        $table -notmatch 'TemporaryGain\s+38\s+74\s+Changed') { throw $table }

    $json = Invoke-CheckedTool 3 $compare @($before, $after, '--json', '--fail-on-change')
    $summary = ($json | ConvertFrom-Json).summary
    if ($summary.changed -ne 4 -or $summary.added -ne 1 -or $summary.removed -ne 1 -or
        $summary.invalid -ne 0 -or $summary.unchanged -ne 5) { throw $json }

    $capture = Get-Content -Raw -LiteralPath $sweep | ConvertFrom-Json
    $capture.Entries[4], $capture.Entries[12] = $capture.Entries[12], $capture.Entries[4]
    $capture | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $document -Encoding utf8
    $same = Invoke-CheckedTool 0 $compare @($sweep, $document, '--json', '--fail-on-change')
    if (($same | ConvertFrom-Json).summary.unchanged -ne 20) { throw $same }

    $capture.Entries[4].Value = 86
    $capture.Entries[20].ResponseHex = 'F0 41 00 00 00 00 33 12 00 00 04 20 05 57 F7'
    $capture.Entries[20].Value = 5
    $capture | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $document -Encoding utf8
    $invalid = Invoke-CheckedTool 1 $compare @($sweep, $document, '--json', '--fail-on-change')
    if (($invalid | ConvertFrom-Json).summary.invalid -ne 2 -or
        $invalid -notmatch 'Unstable sentinel' -or $invalid -notmatch 'decoded response') { throw $invalid }

    $preset = Get-Content -Raw -LiteralPath $before | ConvertFrom-Json
    $preset.name = '<b>Clean</b> {{rows}}'
    $preset.notes = 'Local only'
    $preset | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $document -Encoding utf8
    $null = Invoke-CheckedTool 0 $compare @($document, $after, '--html', $report)
    $html = Get-Content -Raw -LiteralPath $report
    if (!$html.Contains('&lt;b&gt;Clean&lt;/b&gt; {{rows}}') -or
        $html.Contains('Local only') -or !$html.Contains('Only differences (6)')) { throw 'Unsafe report' }
    $null = Invoke-CheckedTool 2 $compare @($after, $document, '--html', $report)
    if ($html -cne (Get-Content -Raw -LiteralPath $report)) { throw 'Existing report changed' }

    '{"schemaVersion":1,"schemaVersion":1}' | Set-Content -LiteralPath $document -Encoding utf8
    $null = Invoke-CheckedTool 2 $compare @($document, $after)
    $null = Invoke-CheckedTool 2 $compare @($before, $after, '--json', '--html', $report)

    $timeout = Join-Path $root 'examples/interrupted-timeout.json'
    $failure = Invoke-CheckedTool 1 $replay @('--interrupted', $timeout)
    if ($failure -notmatch 'Timeout at read 2 \(PanelGain\), attempt 1' -or
        $failure -notmatch 'Quarantined late replies: 1' -or $failure -notmatch 'value 5\.') { throw $failure }

    $identical = Invoke-CheckedTool 0 $compare @($before, $before, '--fail-on-change')
    if ($identical -notmatch 'DelayTime\s+342\s+342\s+Unchanged') { throw $identical }
    foreach ($item in $original) {
        if ((Get-FileHash -LiteralPath $item.Path).Hash -ne $item.Hash) { throw 'Input file changed' }
    }
    Write-Host 'PASS comparison formats, exit codes, file integrity and interrupted replay.'
}
finally {
    [IO.File]::Delete($report)
    [IO.File]::Delete($document)
    $work.Delete()
}
