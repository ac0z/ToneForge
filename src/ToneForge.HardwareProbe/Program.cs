using System.Text.Json;
using ToneForge.AppCore;

if (args.Length != 2 || !string.Equals(args[0], "--output", StringComparison.Ordinal) ||
    string.IsNullOrWhiteSpace(args[1]))
{
    Console.Error.WriteLine("Kullanım: ToneForge.HardwareProbe --output <yeni-evidence.json>");
    return 1;
}

string outputPath;
try { outputPath = Path.GetFullPath(args[1]); }
catch (Exception ex)
{
    Console.Error.WriteLine("Geçersiz çıktı yolu: " + ex.Message);
    return 1;
}

string? parent = Path.GetDirectoryName(outputPath);
if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
{
    Console.Error.WriteLine("Çıktı dizini mevcut olmalı: " + parent);
    return 1;
}

FileStream output;
try
{
    // Reserve the evidence name before opening a MIDI session. Never overwrite a run.
    output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 4096, FileOptions.WriteThrough);
}
catch (Exception ex)
{
    Console.Error.WriteLine("Kanıt dosyası oluşturulamadı: " + ex.Message);
    return 1;
}

DateTimeOffset startedAtUtc = DateTimeOffset.UtcNow;
DeviceSnapshot? snapshot = null;
IReadOnlyList<TrafficEntry> traffic = Array.Empty<TrafficEntry>();
string? error = null;
var checks = new Dictionary<string, bool>();
bool success = false;

using (output)
{
    IAmplifierSession? session = null;
    try
    {
        session = AmplifierSessionFactory.CreateHardware();
        await session.ConnectAsync(CancellationToken.None);
        snapshot = session.CurrentSnapshot;
        if (snapshot.State == ConnectionState.Connected)
            snapshot = await session.RefreshAsync(CancellationToken.None);

        checks["AmpType"] = snapshot.AmpTypeRaw.HasValue;
        checks["PanelGain"] = snapshot.PanelGain.HasValue;
        checks["TemporaryGain"] = snapshot.TemporaryGain.HasValue;
        checks["Volume"] = snapshot.Volume.HasValue;
        checks["Bass"] = snapshot.Bass.HasValue;
        checks["Middle"] = snapshot.Middle.HasValue;
        checks["Treble"] = snapshot.Treble.HasValue;
        checks["Presence"] = snapshot.Presence.HasValue;
        checks["BoosterMod"] = snapshot.BoosterMod.HasValue;
        checks["DelayFx"] = snapshot.DelayFx.HasValue;
        checks["Reverb"] = snapshot.Reverb.HasValue;

        success = snapshot.State == ConnectionState.Connected &&
            string.IsNullOrWhiteSpace(snapshot.Error) &&
            checks.Count == 11 && checks.Values.All(value => value);
        if (!success)
            error = snapshot.Error ?? "Bağlantı veya doğrulanmış 11 alanın okuması tamamlanmadı.";
    }
    catch (Exception ex)
    {
        error = ex.GetType().Name + ": " + ex.Message;
    }
    finally
    {
        if (session != null)
        {
            // Preserve partial MIDI evidence even if an operation threw.
            snapshot = session.CurrentSnapshot;
            traffic = session.Traffic;
            try { session.Dispose(); }
            catch (Exception ex)
            {
                success = false;
                error = (error == null ? "" : error + "; ") +
                    "Oturum kapatma hatası: " + ex.Message;
            }
        }
    }

    var evidence = new
    {
        Schema = "ToneForge.Phase3.ReadOnlyHardwareProbe.v1",
        ReadOnly = true,
        StartedAtUtc = startedAtUtc,
        FinishedAtUtc = DateTimeOffset.UtcNow,
        Success = success,
        Error = error,
        Snapshot = snapshot,
        FieldChecks = checks,
        RawTraffic = traffic
    };

    try
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(evidence,
            new JsonSerializerOptions { WriteIndented = true });
        await output.WriteAsync(json);
        output.Flush(true);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("Kanıt dosyası yazılamadı: " + ex.Message);
        return 1;
    }
}

Console.WriteLine((success ? "OK" : "FAILED") + " | " +
    (snapshot?.State.ToString() ?? "Unknown") + " | " + outputPath);
if (!success && error != null) Console.Error.WriteLine(error);
return success ? 0 : 1;
