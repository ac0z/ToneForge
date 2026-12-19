#nullable enable
using System;
using System.Collections.Generic;
using ToneForge.Gain;
using ToneForge.Protocol;

namespace ToneForge.AppCore;

public enum CapabilityLevel { ReadOnly, Experimental }

public sealed class VerifiedParameter
{
    public string Key { get; }
    public string AddressHex { get; }
    public CapabilityLevel Capability { get; }
    public string EvidencePath { get; }
    internal byte[] Address { get; }

    internal VerifiedParameter(string key, byte a, byte b, byte c, byte d,
        CapabilityLevel capability, string evidencePath)
    {
        Key = key;
        Address = new[] { a, b, c, d };
        AddressHex = BitConverter.ToString(Address).Replace('-', ' ');
        Capability = capability;
        EvidencePath = evidencePath;
    }
}

public static partial class ParameterCatalog
{
    public static readonly byte[] ModelId = { 0, 0, 0, 0x33 };
    public static readonly byte[] OneByte = { 0, 0, 0, 1 };
    public const byte DeviceId = 0;
    public const int ReadTimeoutMilliseconds = 2000;

    // Whitelist: each one-byte RQ1 below was answered by the connected KATANA-50.
    public static readonly IReadOnlyList<VerifiedParameter> Readable = Array.AsReadOnly(new[]
    {
        new VerifiedParameter("AmpType", 0, 0, 4, 0x20, CapabilityLevel.ReadOnly, "evidence/amp-type-read-revised-2026-10-20.json"),
        new VerifiedParameter("PanelGain", 0, 0, 4, 0x21, CapabilityLevel.ReadOnly, "evidence/gain-panel-read-2026-10-20.json"),
        new VerifiedParameter("TemporaryGain", 0x60, 0, 0, 0x52, CapabilityLevel.Experimental, "evidence/gain-hardware-experiment-2026-10-20.json"),
        new VerifiedParameter("Volume", 0, 0, 4, 0x22, CapabilityLevel.ReadOnly, "evidence/panel-parameter-reads-2026-10-20.json"),
        new VerifiedParameter("Bass", 0, 0, 4, 0x23, CapabilityLevel.ReadOnly, "evidence/panel-parameter-reads-2026-10-20.json"),
        new VerifiedParameter("Middle", 0, 0, 4, 0x24, CapabilityLevel.ReadOnly, "evidence/panel-parameter-reads-2026-10-20.json"),
        new VerifiedParameter("Treble", 0, 0, 4, 0x25, CapabilityLevel.ReadOnly, "evidence/panel-parameter-reads-2026-10-20.json"),
        new VerifiedParameter("Presence", 0, 0, 4, 0x26, CapabilityLevel.ReadOnly, "evidence/panel-parameter-reads-2026-10-20.json"),
        new VerifiedParameter("BoosterMod", 0, 0, 4, 0x27, CapabilityLevel.ReadOnly, "evidence/panel-parameter-reads-2026-10-20.json"),
        new VerifiedParameter("DelayFx", 0, 0, 4, 0x28, CapabilityLevel.ReadOnly, "evidence/panel-parameter-reads-2026-10-20.json"),
        new VerifiedParameter("Reverb", 0, 0, 4, 0x29, CapabilityLevel.ReadOnly, "evidence/panel-parameter-reads-2026-10-20.json")
    });

    public static byte[] Request(VerifiedParameter parameter)
    {
        if (parameter == null || !ContainsReadable(parameter))
            throw new InvalidOperationException("Bağımsız RQ1 yalnız doğrulanmış okuma listesi için oluşturulur.");
        // Existing desktop reads now pass through the central evidence registry
        // while preserving the original exact eleven-address allowlist.
        UniversalParameterDescriptor descriptor = UniversalParameterRegistry.Katana50.Require(parameter.Key);
        if (descriptor.AddressHex != parameter.AddressHex || descriptor.DataLength != 1)
            throw new InvalidOperationException("Merkezi kayıt ile fiziksel okuma izin listesi eşleşmiyor.");
        return ParameterSysExCodec.BuildReadRequest(descriptor);
    }

    private static bool ContainsReadable(VerifiedParameter parameter)
    {
        foreach (VerifiedParameter approved in Readable)
            if (ReferenceEquals(parameter, approved)) return true;
        return false;
    }

    public static GainParameterSpec TemporaryGainSpec =>
        new GainParameterSpec(DeviceId, ModelId, new byte[] { 0x60, 0, 0, 0x52 },
            95, 96, 1, "Phase 2 temporary-only SWF path + live 96→95→96 RQ1/DT1 evidence");
}
