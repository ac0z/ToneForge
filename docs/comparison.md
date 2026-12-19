# Compare two saved tones

The [rhythm](../examples/rhythm.json) and [lead](../examples/lead.json) presets are synthetic examples. Both report panel gain 42. The temporary gain moves from 38 to 74. A comparison that collapsed both readings into one field could miss that change entirely.

![Filtered report with six differences, including a temporary gain change and a missing delay feedback value](comparison.png)

## Desktop

In **Preset Library**, save two different drafts with readings. Scroll to **Preset karşılaştırması** (preset comparison), choose A and B and press **Karşılaştır** (compare). **Yalnızca farklar** hides matches. Choose **Listeyi yenile** to refresh the list after external edits.

The panel reads saved copies and leaves the editor draft, audio engine and amp untouched. It compares top-level raw amp, EQ and parameter values. Effect order, software settings, tags and unsaved edits are outside the comparison. The command line below can read the examples directly without installing anything into your preset library.

## Terminal

From the repository root with .NET 10 on Windows, run any of these commands.

```powershell
dotnet run --project src/ToneForge.Compare -c Release -- examples/rhythm.json examples/lead.json
dotnet run --project src/ToneForge.Compare -c Release -- examples/rhythm.json examples/lead.json --json
dotnet run --project src/ToneForge.Compare -c Release -- examples/rhythm.json examples/lead.json --html tones.html
```

The HTML report opens offline in a browser and refuses to overwrite an existing file. It includes the two names, keys, raw values and any data errors. Review these before sharing. It excludes notes, tags, file paths and MIDI frames.

The JSON output uses schema version 1. Rows are sorted by canonical key. A missing value is `null`. Here are three rows from the example.

```json
[
  { "key": "DelayFeedback", "left": 0, "right": null, "change": "removed", "error": null },
  { "key": "PanelGain", "left": 42, "right": 42, "change": "unchanged", "error": null },
  { "key": "TemporaryGain", "left": 38, "right": 74, "change": "changed", "error": null }
]
```

For an automated regression check, add `--fail-on-change`. Invalid readings take priority over ordinary differences.

| Exit | Meaning |
| --- | --- |
| 0 | Comparison finished. With `--fail-on-change`, both sides matched. |
| 1 | The report contains invalid readings. Inspect the row-level errors. |
| 2 | Usage, file or document error, including a report path that already exists. |
| 3 | Valid readings differed and `--fail-on-change` was requested. |

## What gets checked

The command accepts v1 preset files and successful `simulation-sweep` or `physical-rq1-sweep` JSON exports from HardwareReadProbe, up to 1 MiB per file. Reading a saved export never opens a MIDI port. To compare a fresh synthetic capture with the reference, use an unused filename.

```powershell
dotnet run --project src/ToneForge.HardwareReadProbe -c Release -- --simulate-all --include-research --output current.json
dotnet run --project src/ToneForge.Compare -c Release -- examples/simulation-sweep.json current.json --fail-on-change
```

- [SnapshotComparison](../src/ToneForge.AppCore/SnapshotComparison.cs) trims keys and normalizes casing against the registry. It distinguishes omitted values from failed observations. Conflicting EQ or amp-type mirrors, duplicate keys and values outside the encoded width are invalid.
- [SnapshotInput](../src/ToneForge.Compare/SnapshotInput.cs) checks sweep addresses, widths and decoded responses. Each sweep needs a matching opening and closing reading for `AmpType`, `PanelGain` and `SignalChainPattern`. A changed sentinel marks that key invalid. Matching sentinels cannot prove every other value stayed fixed during capture.
- Comparison permits different values and different orderings of independent parameters. For strict checks of transaction order, simulated expected values and audit records, use [replay](replay.md).

The [command-line checks](../scripts/check-tools.ps1) exercise reordered readings, a damaged two-byte value, sentinel drift, HTML escaping and overwrite protection.
