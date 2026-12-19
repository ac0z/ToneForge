namespace ToneForge.ToneDoctor;

/// <summary>Measurements of one finite, interleaved floating-point PCM buffer.</summary>
public sealed record ToneDoctorResult(
    int SampleRate,
    int ChannelCount,
    int FrameCount,
    double Rms,
    double Peak,
    double RmsDbfs,
    double PeakDbfs,
    double? CrestFactorDb,
    double? SpectralCentroidHz,
    double? SpectralRolloffHz,
    double? EstimatedNoiseFloorDbfs,
    double? ObservedDynamicRangeDb,
    bool ClippingDetected,
    IReadOnlyList<ToneDoctorChannelLevel> ChannelLevels,
    IReadOnlyList<SpectrumBin> Spectrum,
    IReadOnlyList<ToneDoctorSuggestion> Suggestions);

public sealed record ToneDoctorChannelLevel(
    int Index, double Rms, double Peak, double RmsDbfs, double PeakDbfs);

/// <summary>One Hann-windowed FFT magnitude bin. Level is an estimated amplitude in dBFS.</summary>
public sealed record SpectrumBin(double FrequencyHz, double LevelDbfs);

/// <summary>A tentative observation; it does not authorize or enact an amplifier change.</summary>
public sealed record ToneDoctorSuggestion(string Code, string Message, string Confidence);
