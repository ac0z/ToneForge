#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace ToneForge.AppCore;

// These states describe evidence on the connected, user-labelled KATANA-50.
// They are not a firmware-wide promise and a small restored write is not FULL_CONTROL.
public enum ParameterVerificationLevel
{
    Discovered,
    ReadVerified,
    WriteExperimental,
    WriteVerified,
    FullControl
}

public enum ParameterReadAccess { None, ResearchOnly, Operational }
public enum ParameterWriteAccess { None, BoundedWorkflowOnly, FullControl }
public enum ParameterValueEncoding { Unsigned7BitBigEndian }
public enum ParameterRangeKind { Unknown, DemonstratedWriteWindow, CompleteRange }
public enum HardwareCompatibility { Unknown, PackageCandidate, ObservedKatana50 }
public enum ParameterReadIntent { Operational, ExplicitResearch }
public enum BoundedWriteWorkflow { Gain96To95To96, Ns147To48To47 }

public sealed class UniversalParameterDescriptor
{
    private readonly byte[]? address;

    public string Key { get; }
    public string AmplifierModel { get; } = "KATANA-50";
    public string FirmwareScope { get; } = "Bilinmiyor; doğrulama yalnız bağlı cihaz oturumuna aittir";
    public string DisplayName { get; }
    public string Category { get; }
    public string? Unit { get; }
    public string? AddressHex { get; }
    public byte[]? Address => address == null ? null : (byte[])address.Clone();
    public int? DataLength { get; }
    public ParameterValueEncoding Encoding { get; } = ParameterValueEncoding.Unsigned7BitBigEndian;
    public int? MinimumValue { get; }
    public int? MaximumValue { get; }
    public int? DefaultValue { get; }
    public ParameterRangeKind RangeKind { get; }
    public ParameterReadAccess ReadAccess { get; }
    public ParameterWriteAccess WriteAccess { get; }
    public ParameterVerificationLevel VerificationLevel { get; }
    public EvidenceLevel SourceEvidenceLevel { get; }
    public HardwareCompatibility Compatibility { get; }
    public MemoryScope MemoryScope { get; }
    public IReadOnlyList<ParameterDependency> Dependencies { get; }
    public IReadOnlyList<string> EvidencePaths { get; }
    public string Caution { get; }

    internal UniversalParameterDescriptor(ParameterKnowledge source)
    {
        Key = source.Key;
        DisplayName = source.DisplayName;
        Category = source.Category;
        AddressHex = source.AddressHex;
        address = source.AddressHex == null ? null : source.AddressHex.Split(' ')
            .Select(s => Convert.ToByte(s, 16)).ToArray();
        DataLength = source.DataLength;
        // The source records a demonstrated write window for only two fields.
        // A full range and default are unknown until separately established.
        MinimumValue = source.KnownMin;
        MaximumValue = source.KnownMax;
        DefaultValue = null;
        RangeKind = source.KnownMin.HasValue
            ? ParameterRangeKind.DemonstratedWriteWindow : ParameterRangeKind.Unknown;
        Unit = null; // Raw DSP units are not inferred from the Tone Studio UI.
        ReadAccess = source.IndependentReadEnabled ? ParameterReadAccess.Operational :
            source.EvidenceLevel >= EvidenceLevel.IndependentRead
                ? ParameterReadAccess.ResearchOnly : ParameterReadAccess.None;
        WriteAccess = source.IndependentWriteEnabled
            ? ParameterWriteAccess.BoundedWorkflowOnly : ParameterWriteAccess.None;
        VerificationLevel = source.EvidenceLevel switch
        {
            EvidenceLevel.ControlledGainWrite or EvidenceLevel.ControlledNs1Write =>
                ParameterVerificationLevel.WriteVerified,
            EvidenceLevel.IndependentRead => ParameterVerificationLevel.ReadVerified,
            _ => ParameterVerificationLevel.Discovered
        };
        SourceEvidenceLevel = source.EvidenceLevel;
        Compatibility = source.EvidenceLevel switch
        {
            EvidenceLevel.Candidate => HardwareCompatibility.Unknown,
            EvidenceLevel.PackageMapped => HardwareCompatibility.PackageCandidate,
            _ => HardwareCompatibility.ObservedKatana50
        };
        MemoryScope = source.MemoryScope;
        Dependencies = Array.AsReadOnly(source.Dependencies.ToArray());
        EvidencePaths = Array.AsReadOnly(source.EvidencePaths.ToArray());
        Caution = source.Caution;
        if ((address == null) != (DataLength == null) ||
            address is { Length: not 4 } || DataLength is < 1 or > 4 ||
            EvidencePaths.Count == 0 ||
            (WriteAccess != ParameterWriteAccess.None &&
             (RangeKind != ParameterRangeKind.DemonstratedWriteWindow ||
              MemoryScope != MemoryScope.Temporary)))
            throw new InvalidOperationException("Parametre kaydı tutarsız: " + Key);
    }
}

public sealed class UniversalParameterRegistry
{
    private readonly IReadOnlyDictionary<string, UniversalParameterDescriptor> byKey;
    public IReadOnlyList<UniversalParameterDescriptor> All { get; }
    public static UniversalParameterRegistry Katana50 { get; } =
        new(ParameterCatalog.Knowledge);

    private UniversalParameterRegistry(IReadOnlyList<ParameterKnowledge> source)
    {
        var entries = source.Select(item => new UniversalParameterDescriptor(item)).ToArray();
        var index = new Dictionary<string, UniversalParameterDescriptor>(StringComparer.Ordinal);
        foreach (UniversalParameterDescriptor entry in entries)
            if (!index.TryAdd(entry.Key, entry))
                throw new InvalidOperationException("Yinelenen parametre: " + entry.Key);
        foreach (UniversalParameterDescriptor entry in entries)
            foreach (ParameterDependency dependency in entry.Dependencies)
                if (dependency.Key == entry.Key || !index.ContainsKey(dependency.Key))
                    throw new InvalidOperationException("Geçersiz parametre bağımlılığı: " + entry.Key);
        if (entries.Count(e => e.ReadAccess == ParameterReadAccess.Operational) !=
                ParameterCatalog.Readable.Count ||
            entries.Count(e => e.WriteAccess != ParameterWriteAccess.None) != 2 ||
            entries.Any(e => e.VerificationLevel == ParameterVerificationLevel.FullControl ||
                e.WriteAccess == ParameterWriteAccess.FullControl))
            throw new InvalidOperationException("Kanıt/yetki haritası beklenen güvenlik sınırından ayrıldı.");
        foreach (VerifiedParameter old in ParameterCatalog.Readable)
            if (!index.TryGetValue(old.Key, out UniversalParameterDescriptor? current) ||
                current.AddressHex != old.AddressHex || current.DataLength != 1 ||
                current.ReadAccess != ParameterReadAccess.Operational)
                throw new InvalidOperationException("Mevcut onaylı okuma haritası değişti: " + old.Key);
        All = Array.AsReadOnly(entries);
        byKey = index;
    }

    public UniversalParameterDescriptor? Find(string key) =>
        key != null && byKey.TryGetValue(key, out UniversalParameterDescriptor? item) ? item : null;

    public UniversalParameterDescriptor Require(string key) =>
        Find(key) ?? throw new KeyNotFoundException("Bilinmeyen parametre: " + key);

    internal bool IsCanonical(UniversalParameterDescriptor? parameter) => parameter != null &&
        byKey.TryGetValue(parameter.Key, out UniversalParameterDescriptor? item) &&
        ReferenceEquals(item, parameter);
}

public static class ParameterSafetyPolicy
{
    public static void DemandRead(UniversalParameterDescriptor parameter,
        ParameterReadIntent intent)
    {
        if (!UniversalParameterRegistry.Katana50.IsCanonical(parameter))
            throw new UnauthorizedAccessException("Kayıt dışı parametre okunamaz.");
        if (parameter.Address == null || parameter.DataLength == null ||
            parameter.ReadAccess == ParameterReadAccess.None ||
            (intent == ParameterReadIntent.Operational &&
             parameter.ReadAccess != ParameterReadAccess.Operational) ||
            !Enum.IsDefined(intent))
            throw new UnauthorizedAccessException("Bu parametre için bağımsız RQ1 yetkisi yok.");
    }

    // Pure frame builders cannot grant hardware writes. An existing, separately
    // gated Gain/NS1 transaction can call this as defense in depth before its DT1.
    public static void DemandBoundedWrite(string key, int value, BoundedWriteWorkflow workflow)
    {
        UniversalParameterDescriptor? item = UniversalParameterRegistry.Katana50.Find(key);
        bool gain = key == "TemporaryGain" && workflow == BoundedWriteWorkflow.Gain96To95To96 &&
            item is { AddressHex: "60 00 00 52", DataLength: 1,
                MemoryScope: MemoryScope.Temporary,
                VerificationLevel: ParameterVerificationLevel.WriteVerified,
                WriteAccess: ParameterWriteAccess.BoundedWorkflowOnly,
                RangeKind: ParameterRangeKind.DemonstratedWriteWindow,
                MinimumValue: 95, MaximumValue: 96 } && value is 95 or 96;
        bool ns1 = key == "NoiseSuppressorThreshold" &&
            workflow == BoundedWriteWorkflow.Ns147To48To47 &&
            item is { AddressHex: "60 00 06 64", DataLength: 1,
                MemoryScope: MemoryScope.Temporary,
                VerificationLevel: ParameterVerificationLevel.WriteVerified,
                WriteAccess: ParameterWriteAccess.BoundedWorkflowOnly,
                RangeKind: ParameterRangeKind.DemonstratedWriteWindow,
                MinimumValue: 47, MaximumValue: 48 } && value is 47 or 48;
        if (!gain && !ns1)
            throw new UnauthorizedAccessException("Yalnız kanıtlanmış dar Gain/NS1 iş akışı yetkilidir.");
    }

    public static void DemandGenericPhysicalWrite(string key, int value) =>
        throw new UnauthorizedAccessException(
            "Genel fiziksel DT1 kapalıdır; yalnız ayrı Gain/NS1 geri yüklemeli iş akışları kullanılabilir.");
}
