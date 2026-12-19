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
| 1 | Reproduced interruption, invalid recording, unsupported sweep or mismatch |
| 2 | Invalid arguments or an unreadable file |

## How replay works

1. The [replay plan](../src/ToneForge.Replay/SweepReplay.cs) fixes the order and expected values of the [probe's simulated sweep](../src/ToneForge.HardwareReadProbe/Program.cs). Changes to either program can therefore expose compatibility regressions.
2. For each key, the [read engine](../src/ToneForge.AppCore/ParameterReadEngine.cs) builds a fresh RQ1 request from the current catalog. An in-memory transport checks the request against the recording and returns the saved DT1 bytes to the regular decoder. The decoder checks the frame, address, device, size and checksum.
3. Replay compares the decoded value with the JSON value and the simulator input. It also compares each generated TX/RX audit pair with the saved pair. Time stamps and descriptive text are ignored.
4. Three parameters appear at both ends of the sweep. The final reads of `AmpType`, `PanelGain` and `SignalChainPattern` must match their opening values.

The default command accepts successful `simulation-sweep` exports in the probe's uppercase, space-separated hex format. Both modes limit input to 1 MiB. A pass establishes consistency with the simulator. It cannot establish device compatibility, timing or audible behavior.

## Replay an interruption

Use the explicit `--interrupted` mode with one of the synthetic traces. Each command reports the first interruption on standard error and exits with code 1, even if a retry succeeds.

```powershell
dotnet run --project src/ToneForge.Replay -c Release -- --interrupted examples/interrupted-timeout.json
dotnet run --project src/ToneForge.Replay -c Release -- --interrupted examples/interrupted-invalid-reply.json
dotnet run --project src/ToneForge.Replay -c Release -- --interrupted examples/interrupted-truncated.json
```

The [timeout trace](../examples/interrupted-timeout.json) starts with a successful AmpType read. Both PanelGain requests use the same address. A valid response carrying value 4 arrives at 120 ms, five milliseconds after the retry started. The trace identifies it as a reply to the expired first request. Only the second attempt's reply can supply the recovered value.

```text
Replay interrupted: Timeout at read 2 (PanelGain), attempt 1, t=110 ms.
Last successful read before failure: read 1 (AmpType), attempt 1, t=5 ms, value 4.
Quarantined late replies: 1.
Recovered on retry: read 2 (PanelGain), attempt 2, t=130 ms, value 5.
```

| Cause | Evidence |
| --- | --- |
| `Timeout` | An explicit timeout event at the request deadline. Only this event permits another attempt. |
| `InvalidReply` | A complete frame failed the regular SysEx decoder. The [invalid reply](../examples/interrupted-invalid-reply.json) has a damaged checksum. |
| `Truncated` | A read, reply or end-of-frame marker is missing. The [truncated trace](../examples/interrupted-truncated.json) ends immediately after the first request. Its last recorded time is 0 ms. |

### Trace format and clock

The [interrupted reader](../src/ToneForge.Replay/InterruptedReplay.cs) accepts `interrupted-simulation-v1`. A trace contains a `TimeoutMs` between 100 and 10000 and a `Reads` array in the same order as the full sweep. End the trace at the first interrupted read, including any retries of that read. A malformed JSON file, a mismatched request or an impossible timeline is a recording error.

- Each read has a `Key` and one to three `Attempts`. Read and attempt numbers are one-based. Each attempt has a `SentMs`, a canonical `RequestHex` and a list of `Events`.
- The replay clock advances through nondecreasing `SentMs` and `AtMs` values without sleeping. An explicit `timeout` must occur at `SentMs + TimeoutMs`. Replies to the active attempt must arrive before that deadline.
- A `reply` carries `Hex` bytes and a `FromAttempt` number. The transport discards replies from expired attempts, including replies received while retrying the same address. Remove the last event from a copy of the timeout example to see the retry end without recovery.
- The trace author supplies `FromAttempt` for the simulation. Real Roland DT1 frames lack a transaction ID. The example cannot establish the age of an unlabelled hardware response. This mode accepts synthetic traces only and never opens the physical transport.

## Run the regression checks

```powershell
dotnet run --project src/ToneForge.Replay.Validation -c Release
```

The [validation executable](../src/ToneForge.Replay.Validation/Program.cs) embeds the [simulated fixture](../examples/simulation-sweep.json) and mutates copies in memory. Cases include a valid response for the wrong address, a damaged checksum, an altered audit record and a changed sentinel with a valid checksum.
