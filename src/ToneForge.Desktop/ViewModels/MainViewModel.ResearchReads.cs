using System.Collections.ObjectModel;
using System.IO;
using ToneForge.AppCore;

namespace ToneForge.Desktop.ViewModels;

public sealed record ResearchReadChoice(string Key, string Name, string AddressHex, int DataLength)
{
    public string Label => $"{Name} · {AddressHex} · {DataLength} bayt";
}

internal sealed record ResearchReadSample(string Key, string AddressHex, int Value,
    DateTimeOffset SampledAtUtc, bool IsSimulation);

public sealed partial class MainViewModel
{
    private ResearchReadChoice? selectedResearchRead;
    private ResearchReadSample? lastResearchRead;
    private bool researchReadFatal;
    private string researchReadStatus = "Açık tekil RQ1 seçilmedi; hiçbir araştırma adresi otomatik okunmaz.";

    public ObservableCollection<ResearchReadChoice> ResearchReadChoices { get; } = new();
    public AsyncCommand ResearchReadCommand { get; private set; } = null!;

    public ResearchReadChoice? SelectedResearchRead
    {
        get => selectedResearchRead;
        set
        {
            if (ReferenceEquals(selectedResearchRead, value)) return;
            selectedResearchRead = value;
            Raise();
            ResearchReadStatus = lastResearchRead is not null && lastResearchRead.Key == value?.Key
                ? FormatResearchRead(lastResearchRead)
                : "Seçili adres için bu oturumda açık tekil RQ1 sonucu yok.";
            Raise(nameof(ResearchReadGateReason));
            ResearchReadCommand?.RaiseCanExecuteChanged();
        }
    }

    public string ResearchReadStatus
    {
        get => researchReadStatus;
        private set { if (researchReadStatus != value) { researchReadStatus = value; Raise(); } }
    }

    public string ResearchReadGateReason
    {
        get
        {
            if (researchReadFatal)
                return "Bu süreçte araştırma RQ1 kilitlendi. USB bağlantısını yenileyip uygulamayı yeniden başlatın.";
            if (!IsConnected) return "Önce KATANA oturumunu bağlayın.";
            if (selectedResearchRead is null || !ResearchReadChoices.Any(choice =>
                    ReferenceEquals(choice, selectedResearchRead)))
                return "Önceden doğrulanmış tekil bir adres seçin.";
            if (session.IsSimulation && researchReadFactoryOverride is null)
                return "Sanal araştırma okuması için test fikstürü tanımlı değil.";
            if (!session.IsSimulation && !PhysicalKatana50Confirmed)
                return "Fiziksel etiketin KATANA-50 olduğunu işaretleyin.";
            return "Yalnız bir RQ1 gönderilir; sonuç ham adres değeridir, efekt etkinliği kanıtı değildir.";
        }
    }

    private bool CanResearchRead => !busy && !researchReadFatal && IsConnected &&
        selectedResearchRead is not null && ResearchReadChoices.Any(choice =>
            ReferenceEquals(choice, selectedResearchRead)) &&
        (session.IsSimulation ? researchReadFactoryOverride is not null : PhysicalKatana50Confirmed);

    private void InitializeResearchReads()
    {
        foreach (UniversalParameterDescriptor parameter in UniversalParameterRegistry.Katana50.All
                     .Where(parameter => parameter.ReadAccess == ParameterReadAccess.ResearchOnly)
                     .OrderBy(parameter => parameter.Category, StringComparer.Ordinal)
                     .ThenBy(parameter => parameter.DisplayName, StringComparer.Ordinal))
            ResearchReadChoices.Add(new ResearchReadChoice(parameter.Key, parameter.DisplayName,
                parameter.AddressHex!, parameter.DataLength!.Value));
        SelectedResearchRead = ResearchReadChoices.FirstOrDefault();
        ResearchReadCommand = new AsyncCommand(ReadSelectedResearchAsync,
            () => CanResearchRead, HandleUnexpectedError);
    }

    private Task ReadSelectedResearchAsync()
    {
        if (!CanResearchRead) return Task.CompletedTask;
        return RunSerializedAsync(async token =>
        {
            ResearchReadChoice choice = selectedResearchRead!;
            UniversalParameterDescriptor descriptor = UniversalParameterRegistry.Katana50.Require(choice.Key);
            if (descriptor.ReadAccess != ParameterReadAccess.ResearchOnly ||
                descriptor.AddressHex != choice.AddressHex || descriptor.DataLength != choice.DataLength)
                throw new UnauthorizedAccessException("Araştırma RQ1 seçimi kanıtlı kayıtla eşleşmiyor.");
            IParameterReadSessionFactory readFactory = session.IsSimulation
                ? researchReadFactoryOverride ?? throw new InvalidOperationException("Sanal okuma kaynağı eksik.")
                : new WinMmParameterReadSessionFactory();
            var audit = new BoundedParameterReadAuditSink(8);
            var engine = new ParameterReadEngine(readFactory, audit);
            try
            {
                // No automatic poll or retry: a late DT1 has no transaction ID.
                ParameterReadResult result = await engine.ReadAsync(choice.Key,
                    ParameterReadIntent.ExplicitResearch,
                    new ParameterReadOptions(2000, 1), token);
                lastResearchRead = new ResearchReadSample(choice.Key, choice.AddressHex,
                    result.Value, DateTimeOffset.UtcNow, session.IsSimulation);
                ResearchReadStatus = FormatResearchRead(lastResearchRead);
                AppendSystem("Araştırma RQ1 eşleşti: " + ResearchReadStatus, "RESULT");
                RefreshHardwareEffectPreview();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                lastResearchRead = null;
                // A physical timeout/invalid response may leave an indistinguishable
                // late DT1. Stop this desktop's automatic session refresh too.
                bool rejectedBeforeSend = error is IPhysicalParameterReadEvidence evidence &&
                    evidence.Outcome.Contains("NO RQ1", StringComparison.Ordinal);
                if (!session.IsSimulation && !rejectedBeforeSend)
                {
                    researchReadFatal = true;
                    manuallyDisconnected = true;
                    await session.DisconnectAsync();
                    SetSnapshot(session.CurrentSnapshot);
                }
                ResearchReadStatus = rejectedBeforeSend
                    ? "RQ1 gönderilmeden ön denetim reddedildi: " + error.Message
                    : "Araştırma RQ1 başarısız: " + error.Message +
                      (session.IsSimulation ? "" : " Otomatik MIDI yenileme durduruldu.");
                AppendSystem(ResearchReadStatus, "ERROR");
                RefreshHardwareEffectPreview();
            }
            finally
            {
                foreach (ParameterReadAuditRecord entry in audit.Records)
                    AppendDiagnostic(new DiagnosticRow(entry.TimeUtc.ToLocalTime().ToString("HH:mm:ss"),
                        session.IsSimulation ? "SANAL RQ1" : "GERÇEK RQ1", entry.Direction,
                        $"{entry.Key} · {entry.Outcome}", entry.Hex,
                        DirectionColor(entry.Direction)));
                Raise(nameof(ResearchReadGateReason));
                ResearchReadCommand.RaiseCanExecuteChanged();
            }
        }, "Araştırma RQ1");
    }

    private static string FormatResearchRead(ResearchReadSample sample) =>
        $"{(sample.IsSimulation ? "SANAL" : "GERÇEK")} tekil RQ1 · " +
        $"{sample.Key} · {sample.AddressHex} · ham {sample.Value} · " +
        $"{sample.SampledAtUtc.ToLocalTime():HH:mm:ss}. Anlık adres örneği; etkin algoritma, " +
        "tür kodu veya firmware desteği kanıtlanmadı.";

    private void ClearResearchReadEvidence()
    {
        if (lastResearchRead is null) return;
        lastResearchRead = null;
        ResearchReadStatus = "Oturum değişti; önceki ham adres örneği geçersiz sayıldı.";
        RefreshHardwareEffectPreview();
    }

    private string ResearchReadDetailFor(string addressHex, int dataLength)
    {
        ResearchReadSample? sample = lastResearchRead;
        UniversalParameterDescriptor? known = UniversalParameterRegistry.Katana50.All.FirstOrDefault(
            parameter => parameter.ReadAccess == ParameterReadAccess.ResearchOnly &&
                         parameter.AddressHex == addressHex && parameter.DataLength == dataLength);
        if (known is null) return "Tekil RQ1 yetkisi yok; ham değer gösterilmez.";
        if (sample is null || sample.Key != known.Key)
            return $"{known.Key}: bu oturumda açık tekil RQ1 istenmedi.";
        return $"{known.Key}: ham {sample.Value} ({sample.SampledAtUtc.ToLocalTime():HH:mm:ss}); " +
               "efekt türü/etkinliği bilinmiyor.";
    }
}
