# ToneForge

[![Windows verification](https://github.com/ac0z/ToneForge/actions/workflows/verify.yml/badge.svg?branch=main)](https://github.com/ac0z/ToneForge/actions/workflows/verify.yml)
[Compare presets](docs/comparison.md) · [Replay a session](docs/replay.md) · [Parameter map](docs/PARAMETER_MAP.md) · [Open work](https://github.com/ac0z/ToneForge/issues)

ToneForge is a C# workbench for exploring a BOSS KATANA-50 and testing guitar effects offline. It started with a question about my amp. When the panel and the temporary patch report different gain values, which one am I actually looking at?

The desktop app keeps the two readings separate. A simulator and a replay tool let me reproduce protocol errors with the amp unplugged. The audio engine lets me measure how a chain of effects changes a signal, down to individual samples.

![Measured response to a synthetic pluck. The first echo arrives at 180 milliseconds and each subsequent echo falls by about 3.35 decibels.](docs/delay.svg)

*Output from [DelayLab](examples/DelayLab/Program.cs) using ToneForge's delay effect. The input is a synthetic 110 Hz pluck. The graph shows the software signal before playback.*

## Try it without an amp

Use the .NET 10 SDK on Windows. The examples require no editor, MIDI driver, recording, API key or audio output.

```powershell
git clone https://github.com/ac0z/ToneForge.git
cd ToneForge
dotnet run --project src/ToneForge.Replay -c Release -- examples/simulation-sweep.json
```

```text
Replay passed: 23 reads, 20 parameters, 3 stable sentinels, 46 audit records.
```

**Find a regression.** One response encodes a delay time of 342 in two seven-bit bytes. Dropping the high byte produces 86, a plausible value that can slip past a range check. [Change one field in a copy](docs/replay.md#reproduce-a-decoding-regression) to see the replay command flag the exact read and stop.

**Compare two tones.** Both example presets have panel gain 42. Their temporary gain changes from 38 to 74. Delay feedback is zero in the first preset and absent in the second. The [comparison guide](docs/comparison.md) covers the desktop view, JSON output and a standalone HTML report.

```powershell
dotnet run --project src/ToneForge.Compare -c Release -- examples/rhythm.json examples/lead.json
```

**Investigate a timeout.** Try the [interrupted session](docs/replay.md#replay-an-interruption). A reply arrives after its request expires and the next attempt is already waiting on the same address. The synthetic trace shows which reply the simulator discarded and why.

**Measure a delay.** This example also runs independently on .NET 10 without WPF. It compares each sample against a reference and checks that changing the block size from 257 to 480 frames leaves the result unchanged.

```powershell
dotnet run --project examples/DelayLab -c Release
```

**Explore the desktop.** The WPF interface currently uses Turkish labels. Launch in simulation, look for *SANAL MOD* and select *Yenile* to refresh the panel. In *Audio Lab*, select the synthetic 440 Hz input to make a local recording. Use the software pedalboard to process a copy offline.

```powershell
dotnet run --project src/ToneForge.Desktop -c Release -- --simulate
```

Try the same two-byte read in the desktop. Pick the delay time entry at `60 00 05 62` and click *Yalnız seçili adresi oku* (read selected address). The status should show *SANAL* (simulated) and *ham 342* (raw value 342).

Simulation is the desktop default. The only startup argument that enables device access is `--hardware` on its own. Switching modes requires a restart. Local presets and audio files live under `%LOCALAPPDATA%\ToneForge`.

## How it works

```mermaid
flowchart LR
    UI[WPF desktop] --> Session[Amplifier session]
    UI --> Presets[Local preset library]
    Presets --> Diff[Raw parameter comparison]
    Compare[Compare CLI] --> Diff
    Session --> Panel[Panel snapshot]
    UI -->|Selected address| Reads[Parameter read engine]
    Probe[Sweep CLI] --> Reads
    Replay[Replay CLI] --> Reads
    Reads --> Codec[SysEx codec]
    Reads --> Sim[Simulated replies]
    Reads --> Recorded[Recorded replies]
    Reads --> WinMM[Opt-in WinMM reads]
    UI --> Audio[Audio Lab]
    Audio --> Analysis[Tone Doctor]
    Audio --> Offline[Offline renderer]
    Offline --> DSP[DSP chain]
    DSP --> File[New WAV file]
```

| Area | Implementation | Design decision |
| --- | --- | --- |
| Device reads | [Registry](src/ToneForge.AppCore/UniversalParameterRegistry.cs) and [WinMM adapter](src/ToneForge.AppCore/WinMmParameterReadSessionFactory.cs) | Only allowlisted requests reach the adapter. A physical timeout blocks further reads in that process so a late response cannot satisfy a later request. |
| Session replay | [Replay transport](src/ToneForge.Replay/SweepReplay.cs) | Rebuild each request from the current registry and pass the saved response through the same decoder used by the probe. |
| A/B comparison | [Comparison engine](src/ToneForge.AppCore/SnapshotComparison.cs) | Normalize keys, validate widths and repeated readings, and distinguish a recorded zero from an absent field. |
| Audio processing | [DSP chain](src/ToneForge.Dsp/DspChain.cs) and [offline renderer](src/ToneForge.Offline/OfflineDspRenderer.cs) | Process float samples in blocks. Preserve the original WAV. Available effects include a gate, compressor, overdrive, three-band EQ, delay and reverb. |
| Presets | [Preset store](src/ToneForge.AppCore/ToneForgePresets.cs) | Hardware candidates and software effects occupy separate lanes. Restoring a draft changes local state only. |

## Verification

Run the same build and checks as [Windows CI](.github/workflows/verify.yml) from PowerShell 7.

```powershell
./scripts/verify.ps1
```

The [runner](scripts/verify.ps1) builds the Release solution, runs 16 validation executables, replays a fresh simulated sweep and verifies the delay response. It also [checks the command lines](scripts/check-tools.ps1) for stable comparisons, invalid input, file preservation and timeout recovery. The reported counts are individual assertions. Examples include [wrong-device and late MIDI replies](src/ToneForge.ParameterEngine.Validation/WinMmParameterReadValidation.cs), [preset comparisons](src/ToneForge.Desktop.Validation/PresetComparisonChecks.cs) and [WAV output collisions](src/ToneForge.Offline.Validation/Program.cs).

## Hardware scope

This is an independent project for the original KATANA-50. The [parameter map](docs/PARAMETER_MAP.md) explains which readings were observed on one unit and which controls remain unverified. The simulator cannot establish firmware compatibility or audible behavior.

The desktop keeps live audio output disabled. Physical probes and narrowly scoped write experiments are separate from the examples above. No manual hardware step is required for CI.

## Next experiments

The [next delay experiment](https://github.com/ac0z/ToneForge/issues/3) will measure tail loss when switching sample rates and compare a reset with a short fade. The current reference covers a fixed sample rate across two block sizes.
