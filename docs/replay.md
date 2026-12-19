# Replay a simulated amp session

ToneForge can check a saved sweep against the current parameter catalog and SysEx decoder. The replay command reads one JSON file. It opens no MIDI ports, sends no messages and leaves the file unchanged.

Run these commands from the repository root on Windows with the .NET 10 SDK.

## Try the included session

```powershell
dotnet run --project src/ToneForge.Replay -c Release -- examples/simulation-sweep.json
```

Expected output

```text
Replay passed: 23 reads, 20 parameters, 3 stable sentinels, 46 audit records.
```

To check a fresh export, use a new file name. The probe refuses to overwrite an existing recording.

```powershell
dotnet run --project src/ToneForge.HardwareReadProbe -c Release -- --simulate-all --include-research --output session.json
dotnet run --project src/ToneForge.Replay -c Release -- session.json
```

## Reproduce a decoding regression

The probe encodes delay time in two seven-bit bytes. Dropping the high byte would turn 342 into 86. This example changes the reported value in a copy and preserves the original response bytes.

```powershell
$session = Get-Content -Raw examples/simulation-sweep.json | ConvertFrom-Json
$session.Entries[12].Value = 86
$session | ConvertTo-Json -Depth 8 | Out-File -Encoding utf8 -NoClobber changed.json
dotnet run --project src/ToneForge.Replay -c Release -- changed.json
```

The diagnostic uses one-based read numbers. The CLI exits with code 1 on the first discrepancy.

```text
Replay failed: Read 13 (DelayTime): Value expected 342, got 86.
```

| Exit code | Meaning |
| --- | --- |
| 0 | Replay passed or help was requested |
| 1 | Invalid recording, unsupported sweep or mismatch |
| 2 | Invalid arguments or an unreadable file |

## How replay works

1. The [replay plan](../src/ToneForge.Replay/SweepReplay.cs) fixes the order and expected values of the [probe's simulated sweep](../src/ToneForge.HardwareReadProbe/Program.cs). Changes to either program can therefore expose compatibility regressions.
2. For each key, the [read engine](../src/ToneForge.AppCore/ParameterReadEngine.cs) builds a fresh RQ1 request from the current catalog. An in-memory transport checks the request against the recording and returns the saved DT1 bytes to the regular decoder. The decoder checks the frame, address, device, size and checksum.
3. Replay compares the decoded value with the JSON value and the simulator input. It also compares each generated TX/RX audit pair with the saved pair. Time stamps and descriptive text are ignored.
4. Three parameters appear at both ends of the sweep. The final reads of `AmpType`, `PanelGain` and `SignalChainPattern` must match their opening values.

The CLI accepts successful `simulation-sweep` exports up to 1 MiB in the probe's uppercase, space-separated hex format. Single reads, failed captures and physical sessions are outside this format. A pass establishes consistency with the simulator. It cannot establish device compatibility, timing or audible behavior.

## Run the regression checks

```powershell
dotnet run --project src/ToneForge.Replay.Validation -c Release
```

The [validation executable](../src/ToneForge.Replay.Validation/Program.cs) embeds the [simulated fixture](../examples/simulation-sweep.json) and mutates copies in memory. Cases include a valid response for the wrong address, a damaged checksum, an altered audit record and a changed sentinel with a valid checksum.
