#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace ToneForge.AppCore;

public enum PedalboardSlotKind
{
    Amp,
    Booster,
    Modulation,
    Delay,
    Reverb,
    NoiseSuppressor,
    Eq
}

public sealed record PedalboardSlotState(PedalboardSlotKind Kind, string? EffectId);

public sealed class PedalboardSnapshot
{
    public PedalboardSnapshot(IEnumerable<PedalboardSlotState> hardwareSlots,
        IEnumerable<PedalboardSlotState> softwareSlots)
    {
        ArgumentNullException.ThrowIfNull(hardwareSlots);
        ArgumentNullException.ThrowIfNull(softwareSlots);
        HardwareSlots = Array.AsReadOnly(hardwareSlots.ToArray());
        SoftwareSlots = Array.AsReadOnly(softwareSlots.ToArray());
    }

    public IReadOnlyList<PedalboardSlotState> HardwareSlots { get; }
    public IReadOnlyList<PedalboardSlotState> SoftwareSlots { get; }
}

public sealed record PedalboardSlotView(int Position, PedalboardSlotKind Kind,
    EffectExecutionEnvironment Environment, string? EffectId, string? EffectName,
    EffectSupportStatus? SupportStatus)
{
    // An assignment is a user sketch, never a live hardware or software state.
    public bool IsDraftOnly => true;
}

// Only models a proposed layout. It contains no transport, MIDI message,
// audio graph, activation flag, preset writer, or physical chain order.
public sealed class PedalboardDraft
{
    private readonly EffectCapabilityRegistry registry;
    private List<PedalboardSlotState> hardware = InitialSlots();
    private List<PedalboardSlotState> software = InitialSlots();

    public PedalboardDraft(EffectCapabilityRegistry registry) =>
        this.registry = registry ?? throw new ArgumentNullException(nameof(registry));

    public IReadOnlyList<PedalboardSlotView> HardwareEntries =>
        Views(hardware, EffectExecutionEnvironment.HardwareKatanaDsp);

    public IReadOnlyList<PedalboardSlotView> SoftwareEntries =>
        Views(software, EffectExecutionEnvironment.SoftwareToneForgeDsp);

    public string SignalChainNote =>
        "Yazılım sırası çevrim dışı DSP aktarımında kullanılır; KATANA fiziksel zinciri ve canlı çıkış doğrulanmadı.";

    public IReadOnlyList<string> Warnings
    {
        get
        {
            var warnings = new List<string>();
            if (hardware.Any(s => s.EffectId != null))
                warnings.Add("Donanım algoritma adayları etkin değildir; bağlı firmware, tür kodu ve gerçek zincir bilinmiyor.");
            if (software.Any(s => s.EffectId != null &&
                registry.Find(s.EffectId)?.Status == EffectSupportStatus.SoftwareDspPlanned))
                warnings.Add("Yazılım efektleri plan durumundadır; ses işleme ve yönlendirme uygulanmadı.");
            if (software.Any(s => s.EffectId != null &&
                registry.Find(s.EffectId)?.Status == EffectSupportStatus.SoftwareDspOfflineVerified))
                warnings.Add("Yazılım efektleri yalnız yerel WAV üzerinde çalışır; canlı ses çıkışı kapalıdır.");
            var shared = hardware.Where(s => s.EffectId != null)
                .Select(s => registry.Find(s.EffectId!)?.SourceSlot)
                .Where(s => s is not null and not "unknown")
                .GroupBy(s => s!, StringComparer.Ordinal)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToArray();
            if (shared.Length != 0)
                warnings.Add("Aynı donanım kaynak slotu birden çok taslakta: " +
                    string.Join(", ", shared) + "; eşzamanlı destek doğrulanmadı.");
            return warnings.AsReadOnly();
        }
    }

    public bool CanAssign(EffectExecutionEnvironment environment, PedalboardSlotKind slot,
        string effectId)
    {
        if (string.IsNullOrWhiteSpace(effectId)) return false;
        EffectCapability? effect = registry.Find(effectId);
        if (effect == null) return false;
        try
        {
            List<PedalboardSlotState> lane = Lane(environment);
            if (!lane.Any(s => s.Kind == slot) ||
                lane.Any(s => s.Kind != slot && s.EffectId == effectId)) return false;
            ValidateAssignment(environment, slot, effect);
            return true;
        }
        catch (InvalidOperationException) { return false; }
        catch (ArgumentOutOfRangeException) { return false; }
    }

    public void Assign(EffectExecutionEnvironment environment, PedalboardSlotKind slot,
        string effectId)
    {
        if (string.IsNullOrWhiteSpace(effectId))
            throw new ArgumentException("Efekt kimliği gerekli.", nameof(effectId));
        List<PedalboardSlotState> lane = Lane(environment);
        EffectCapability effect = registry.Find(effectId) ??
            throw new ArgumentException("Katalogda olmayan efekt: " + effectId, nameof(effectId));
        ValidateAssignment(environment, slot, effect);
        if (lane.Any(s => s.Kind != slot && s.EffectId == effectId))
            throw new InvalidOperationException("Aynı efekt bir taslak zincirde iki kez atanamaz.");
        int index = lane.FindIndex(s => s.Kind == slot);
        lane[index] = new PedalboardSlotState(slot, effectId);
    }

    public void Clear(EffectExecutionEnvironment environment, PedalboardSlotKind slot)
    {
        List<PedalboardSlotState> lane = Lane(environment);
        int index = RequireSlot(lane, slot);
        lane[index] = new PedalboardSlotState(slot, null);
    }

    public void Move(EffectExecutionEnvironment environment, PedalboardSlotKind slot,
        int targetIndex)
    {
        List<PedalboardSlotState> lane = Lane(environment);
        if (targetIndex < 0 || targetIndex >= lane.Count)
            throw new ArgumentOutOfRangeException(nameof(targetIndex));
        int sourceIndex = RequireSlot(lane, slot);
        PedalboardSlotState item = lane[sourceIndex];
        lane.RemoveAt(sourceIndex);
        lane.Insert(targetIndex, item);
    }

    public PedalboardSnapshot Snapshot() => new(hardware, software);

    public void Restore(PedalboardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        // Validate both lanes completely before changing either one.
        List<PedalboardSlotState> restoredHardware = ValidateLane(snapshot.HardwareSlots,
            EffectExecutionEnvironment.HardwareKatanaDsp);
        List<PedalboardSlotState> restoredSoftware = ValidateLane(snapshot.SoftwareSlots,
            EffectExecutionEnvironment.SoftwareToneForgeDsp);
        hardware = restoredHardware;
        software = restoredSoftware;
    }

    private List<PedalboardSlotState> ValidateLane(IReadOnlyList<PedalboardSlotState> states,
        EffectExecutionEnvironment environment)
    {
        if (states.Count != Enum.GetValues<PedalboardSlotKind>().Length ||
            states.Any(s => s == null || !Enum.IsDefined(s.Kind)) ||
            states.Select(s => s.Kind).Distinct().Count() != states.Count)
            throw new ArgumentException("Taslak slotları eksik, yinelenmiş veya geçersiz.");
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        foreach (PedalboardSlotState state in states)
        {
            if (state.EffectId == null) continue;
            EffectCapability effect = registry.Find(state.EffectId) ??
                throw new ArgumentException("Taslak bilinmeyen efekt içeriyor: " + state.EffectId);
            ValidateAssignment(environment, state.Kind, effect);
            if (!assigned.Add(state.EffectId))
                throw new ArgumentException("Taslak aynı efekti iki kez içeriyor.");
        }
        return states.ToList();
    }

    private static void ValidateAssignment(EffectExecutionEnvironment environment,
        PedalboardSlotKind slot, EffectCapability effect)
    {
        if (effect.ExecutionEnvironment != environment ||
            effect.Status is EffectSupportStatus.UnsupportedUnknown ||
            (environment == EffectExecutionEnvironment.HardwareKatanaDsp &&
             effect.Status is not (EffectSupportStatus.HardwareCandidate or EffectSupportStatus.HardwareVerified)) ||
            (environment == EffectExecutionEnvironment.SoftwareToneForgeDsp &&
             effect.Status is not (EffectSupportStatus.SoftwareDspPlanned or
                 EffectSupportStatus.SoftwareDspOfflineVerified)))
            throw new InvalidOperationException("Efekt yanlış kaynak zincirine atanamaz.");
        if (!FitsDraftSlot(slot, effect))
            throw new InvalidOperationException("Efekt bu kavramsal slota ait değil.");
    }

    private static bool FitsDraftSlot(PedalboardSlotKind slot, EffectCapability effect)
    {
        if (slot == PedalboardSlotKind.Amp) return false; // Fixed anchor; no amp algorithm in the 74 effects.
        if (effect.SourceSlot is "NS1" or "NS2")
            return slot == PedalboardSlotKind.NoiseSuppressor;
        if (effect.ExecutionEnvironment == EffectExecutionEnvironment.SoftwareToneForgeDsp &&
            effect.Id == "toneforge-noise-gate" && effect.Category == "dynamics-filter")
            return slot == PedalboardSlotKind.NoiseSuppressor;
        return slot switch
        {
            PedalboardSlotKind.Booster => effect.Category == "booster",
            PedalboardSlotKind.Modulation => effect.Category is "modulation" or "pitch" or "dynamics-filter",
            PedalboardSlotKind.Delay => effect.Category == "delay",
            PedalboardSlotKind.Reverb => effect.Category == "reverb",
            PedalboardSlotKind.Eq => effect.Category == "eq",
            _ => false
        };
    }

    private IReadOnlyList<PedalboardSlotView> Views(List<PedalboardSlotState> lane,
        EffectExecutionEnvironment environment) =>
        Array.AsReadOnly(lane.Select((state, position) =>
        {
            EffectCapability? effect = state.EffectId == null ? null : registry.Find(state.EffectId);
            return new PedalboardSlotView(position, state.Kind, environment,
                state.EffectId, effect?.Name, effect?.Status);
        }).ToArray());

    private List<PedalboardSlotState> Lane(EffectExecutionEnvironment environment) =>
        environment switch
        {
            EffectExecutionEnvironment.HardwareKatanaDsp => hardware,
            EffectExecutionEnvironment.SoftwareToneForgeDsp => software,
            _ => throw new ArgumentOutOfRangeException(nameof(environment))
        };

    private static int RequireSlot(List<PedalboardSlotState> lane, PedalboardSlotKind slot)
    {
        int index = lane.FindIndex(s => s.Kind == slot);
        return index < 0 ? throw new ArgumentOutOfRangeException(nameof(slot)) : index;
    }

    private static List<PedalboardSlotState> InitialSlots() =>
        Enum.GetValues<PedalboardSlotKind>()
            .Select(kind => new PedalboardSlotState(kind, null)).ToList();
}
