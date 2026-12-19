// Fixed-scope Phase 4.5 entry point. No arbitrary address or value arguments.
using System.Text.Json;
using ToneForge.AppCore;
using ToneForge.Ns1;

string? outputPath = null;
string? journalPath = null;
bool experiment = false, verifyRestored = false, modelConfirmed = false;
bool masterLowConfirmed = false, experimentAuthorized = false;
int timeout = 2000;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--experiment": experiment = true; break;
        case "--verify-restored": verifyRestored = true; break;
        case "--model-confirmed": modelConfirmed = true; break;
        case "--master-low-confirmed": masterLowConfirmed = true; break;
        case "--approved-ns1-47-48-47": experimentAuthorized = true; break;
        case "--output" when i + 1 < args.Length: outputPath = args[++i]; break;
        case "--journal" when i + 1 < args.Length: journalPath = args[++i]; break;
        case "--timeout-ms" when i + 1 < args.Length && int.TryParse(args[i + 1], out int value):
            timeout = value; i++; break;
        default:
            Console.Error.WriteLine("Geçersiz seçenek: " + args[i]);
            return 2;
    }
}

if (experiment == verifyRestored || !modelConfirmed ||
    (experiment && (!masterLowConfirmed || !experimentAuthorized || journalPath != null)) ||
    (verifyRestored && (journalPath == null || experimentAuthorized || masterLowConfirmed)) ||
    outputPath == null || timeout is < 500 or > 10_000)
{
    Console.Error.WriteLine("Kullanım: --experiment --model-confirmed --master-low-confirmed " +
        "--approved-ns1-47-48-47 --output <yeni.json> | " +
        "--verify-restored --model-confirmed --journal <ilk-günlük.json> --output <yeni.json>");
    return 2;
}

string safetyDirectory = Path.Combine(Environment.GetFolderPath(
    Environment.SpecialFolder.LocalApplicationData), "ToneForge", "Evidence");
var safetyJournal = new FileNs1ThresholdJournal(safetyDirectory);
string mode = experiment ? "Experiment" : "SeparateSessionReadback";
Ns1ExperimentResult? transaction = null;
Ns1TrafficRecord[]? separateTraffic = null;
int? separateValue = null;
string? error = null;
bool success = false;

try
{
    outputPath = Path.GetFullPath(outputPath);
    if (!Directory.Exists(Path.GetDirectoryName(outputPath)))
        throw new DirectoryNotFoundException("Kanıt çıktı dizini mevcut olmalı.");
    // Reserve an unwritten evidence file before any MIDI access. Each result
    // is also fsynced into the separate safety journal before each DT1.
    using var evidence = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 4096, FileOptions.WriteThrough);
    try
    {
        if (experiment)
        {
            string? priorGain = GainSafetyJournal.FindUnresolved(safetyDirectory);
            string? priorNs1 = FileNs1ThresholdJournal.FindUnresolved(safetyDirectory);
            if (priorGain != null || priorNs1 != null)
                throw new InvalidOperationException(priorGain ?? priorNs1);
            using var transport = new ToneForgeMidiNs1Transport();
            transaction = new Ns1ThresholdController(transport, safetyJournal).Execute(timeout);
            success = transaction.IsRestored;
            if (!success) error = transaction.Error ?? transaction.Status;
        }
        else
        {
            // A separate process creates a fresh MIDI transport and may send
            // only one NS1 Threshold RQ1. It cannot send any DT1.
            if (!File.Exists(journalPath))
                throw new FileNotFoundException("İlk NS1 güvenlik günlüğü bulunamadı.", journalPath);
            using var transport = new ToneForgeMidiNs1Transport();
            var controller = new Ns1ThresholdController(transport, safetyJournal);
            separateValue = controller.ReadThreshold(timeout);
            separateTraffic = controller.Traffic;
            if (separateValue != 47)
                throw new InvalidDataException("Ayrı oturumda NS1 Threshold=47 değil.");
            safetyJournal.ConfirmSeparateSessionReadback(journalPath, separateTraffic);
            string? unresolved = FileNs1ThresholdJournal.FindUnresolved(safetyDirectory);
            if (unresolved != null)
                throw new InvalidDataException("Ayrı oturum günlüğü çözülmedi: " + unresolved);
            success = true;
        }
    }
    catch (Exception ex) { error = ex.GetType().Name + ": " + ex.Message; }

    byte[] json = JsonSerializer.SerializeToUtf8Bytes(new
    {
        Schema = "ToneForge.Phase4_5.Ns1Run.v1",
        CapturedAtUtc = DateTimeOffset.UtcNow,
        Mode = mode,
        DeviceLabel = "KATANA-50 (önceki fiziksel kullanıcı teyidi)",
        Firmware = "bilinmiyor",
        ModelConfirmed = modelConfirmed,
        MasterLowConfirmed = masterLowConfirmed,
        ApprovedExactExperiment = experimentAuthorized,
        ReadOnly = verifyRestored,
        Transaction = transaction,
        SeparateSessionValue = separateValue,
        SeparateSessionTraffic = separateTraffic,
        SafetyJournalPath = transaction?.JournalPath ?? journalPath,
        StageVerified = success,
        Success = verifyRestored && success,
        SeparateSessionPending = experiment && success,
        Error = error
    }, new JsonSerializerOptions { WriteIndented = true });
    await evidence.WriteAsync(json);
    evidence.Flush(true);
    string headline = !success ? "FAILED" : experiment ?
        "FIRST_SESSION_RESTORED; SEPARATE_RQ1_PENDING" : "COMPLETE";
    Console.WriteLine(headline + " | " + mode + " | " + outputPath);
    if (transaction?.JournalPath != null)
        Console.WriteLine("Safety journal: " + transaction.JournalPath);
    if (error != null) Console.Error.WriteLine(error);
    return success ? 0 : 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
    return 1;
}
