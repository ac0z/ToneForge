#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ToneForge.AppCore;

public enum ConnectionState
{
    Disconnected,
    Available,
    Connected,
    Busy,
    Error,
    Simulation
}

public sealed class DeviceSnapshot
{
    public ConnectionState State { get; set; } = ConnectionState.Disconnected;
    public string DeviceLabel { get; set; } = "—";
    public string FirmwareLabel { get; set; } = "Bilinmiyor";
    public string InputPortName { get; set; } = "—";
    public string OutputPortName { get; set; } = "—";
    public string AmpTypeLabel { get; set; } = "—";
    public int? AmpTypeRaw { get; set; }
    public int? PanelGain { get; set; }
    public int? TemporaryGain { get; set; }
    public int? Volume { get; set; }
    public int? Bass { get; set; }
    public int? Middle { get; set; }
    public int? Treble { get; set; }
    public int? Presence { get; set; }
    // These are combined PANEL selector codes, not independent DSP parameters.
    public int? BoosterMod { get; set; }
    public int? DelayFx { get; set; }
    public int? Reverb { get; set; }
    public bool GainWriteLocked { get; set; }
    public string? GainWriteLockReason { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset SampledAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DeviceSnapshot Copy() => (DeviceSnapshot)MemberwiseClone();

    // Research candidates deliberately have no live value. A PANEL selector is
    // returned as one code; it is never expanded into independent effect values.
    public int? GetRawValue(string key) => key switch
    {
        "AmpType" => AmpTypeRaw,
        "PanelGain" => PanelGain,
        "TemporaryGain" => TemporaryGain,
        "Volume" => Volume,
        "Bass" => Bass,
        "Middle" => Middle,
        "Treble" => Treble,
        "Presence" => Presence,
        "BoosterMod" => BoosterMod,
        "DelayFx" => DelayFx,
        "Reverb" => Reverb,
        _ => null
    };
}

public sealed class TrafficEntry
{
    public long Sequence { get; init; }
    public DateTimeOffset TimeUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Direction { get; init; } = "";
    public string Operation { get; init; } = "";
    public string Hex { get; init; } = "";
    public string Outcome { get; init; } = "";
    public bool IsSimulation { get; init; }
}

public sealed class GainExperimentResult
{
    public string Status { get; init; } = "Rejected";
    public int? Original { get; init; }
    public int? Changed { get; init; }
    public int? Restored { get; init; }
    public bool IsRestored { get; init; }
    public string? Error { get; init; }
    public string? JournalPath { get; init; }
}

public interface IAmplifierSession : IDisposable
{
    bool IsSimulation { get; }
    DeviceSnapshot Snapshot { get; }
    DeviceSnapshot CurrentSnapshot { get; }
    IReadOnlyList<TrafficEntry> Traffic { get; }
    event EventHandler? StateChanged;
    Task ConnectAsync(CancellationToken cancellationToken);
    Task<DeviceSnapshot> RefreshAsync(CancellationToken cancellationToken);
    Task DisconnectAsync();
    Task<GainExperimentResult> RunGainExperimentAsync(bool masterLowConfirmed,
        bool physicalKatana50Confirmed, CancellationToken cancellationToken);
}

public static class AmplifierSessionFactory
{
    public static IAmplifierSession CreateHardware() =>
        new KatanaAmplifierSession(new HardwareKatanaAdapter());

    public static SimulatedAmplifierSession CreateSimulation() =>
        new SimulatedAmplifierSession();

    // Test-only simulation of the same durable journal gate used by hardware.
    public static SimulatedAmplifierSession CreateSimulationForValidation(string journalDirectory) =>
        new SimulatedAmplifierSession(journalDirectory);
}
