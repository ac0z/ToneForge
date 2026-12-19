using System.Text.Json;
using ToneForge.PassiveReadProbe;

if (args.Length == 1 && args[0] == "--list")
{
    Console.WriteLine("Phase 4 pasif blok adayları; firmware bilinmiyor; salt okunur RQ1:");
    foreach (ToneForgePassiveReadCandidate candidate in PassiveCandidateProbe.Allowlist)
        Console.WriteLine($"{candidate.Key,-16} {candidate.AddressHex} boyut={candidate.Length} {candidate.Evidence}");
    return 0;
}

bool read = false, simulate = false, modelConfirmed = false;
string? outputPath = null;
var keys = new List<string>();
int timeout = 2000;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--read": read = true; break;
        case "--simulate": simulate = true; break;
        case "--model-confirmed": modelConfirmed = true; break;
        case "--allow" when i + 1 < args.Length: keys.Add(args[++i]); break;
        case "--output" when i + 1 < args.Length: outputPath = args[++i]; break;
        case "--timeout-ms" when i + 1 < args.Length && int.TryParse(args[i + 1], out int value):
            timeout = value; i++; break;
        default:
            Console.Error.WriteLine("Geçersiz argüman: " + args[i]);
            return 2;
    }
}

if (read == simulate || (read && !modelConfirmed) || outputPath == null)
{
    Console.Error.WriteLine("Kullanım: --list | (--simulate|--read --model-confirmed) " +
        "--allow <tek-izinli-ad> --output <yeni.json> [--timeout-ms 2000]");
    return 2;
}

try
{
    // Validate the entire operator list before reserving evidence or opening WinMM.
    if (keys.Count != 1)
        throw new ArgumentException("Tek bir açık --allow anahtarı gerekli.");
    foreach (string key in keys) PassiveCandidateProbe.Resolve(key);
    if (timeout is < 500 or > 10_000) throw new ArgumentOutOfRangeException(nameof(timeout));
    outputPath = Path.GetFullPath(outputPath);
    if (!Directory.Exists(Path.GetDirectoryName(outputPath)))
        throw new DirectoryNotFoundException("Kanıt çıktı dizini mevcut olmalı.");

    using var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 4096, FileOptions.WriteThrough);
    IReadOnlyCandidateTransport transport = simulate
        ? new SimulatedCandidateTransport() : new RealCandidateTransport();
    CandidateProbeRun result = PassiveCandidateProbe.Run(keys, transport, timeout, simulate);
    byte[] json = JsonSerializer.SerializeToUtf8Bytes(result,
        new JsonSerializerOptions { WriteIndented = true });
    await output.WriteAsync(json);
    output.Flush(true);
    Console.WriteLine($"{(result.Success ? "OK" : "FAILED")} | " +
        $"{result.Entries.Count}/{keys.Count} | {(simulate ? "SANAL" : "GERÇEK")} | {outputPath}");
    return result.Success ? 0 : 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
    return 1;
}
