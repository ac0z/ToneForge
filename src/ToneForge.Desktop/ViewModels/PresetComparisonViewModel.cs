using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using ToneForge.AppCore;

namespace ToneForge.Desktop.ViewModels;

public sealed record PresetDifferenceRow(SnapshotDifference Difference)
{
    public string Name => UniversalParameterRegistry.Katana50.Find(Difference.Key)?.DisplayName
        ?? Difference.Key;
    public string A => Difference.Left?.ToString() ?? "—";
    public string B => Difference.Right?.ToString() ?? "—";
    public string Status => Difference.Change switch
    {
        SnapshotChange.Added => "Eklendi",
        SnapshotChange.Removed => "Çıkarıldı",
        SnapshotChange.Changed => $"Değişti  ({Difference.Right - Difference.Left:+0;-0;0})",
        SnapshotChange.Unchanged => "Aynı",
        SnapshotChange.Invalid => "Geçersiz",
        _ => throw new InvalidOperationException()
    };
}

// The comparison owns its selections and output. It never needs the editor draft,
// the pedalboard or an amplifier session, even when the main window is connected.
public sealed class PresetComparisonViewModel : INotifyPropertyChanged
{
    private readonly ToneForgePresetStore store;
    private ToneForgePresetSummary? left, right;
    private IReadOnlyList<PresetDifferenceRow>? result;
    private bool differencesOnly;
    private string status = "";

    internal PresetComparisonViewModel(ToneForgePresetStore store)
    {
        this.store = store;
        CompareCommand = new AsyncCommand(CompareAsync,
            () => left != null && right != null && left.Id != right.Id, ShowError);
        RefreshCommand = new AsyncCommand(() =>
        {
            SetLibrary(store.ListAvailable());
            return Task.CompletedTask;
        }, () => true, ShowError);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public AsyncCommand CompareCommand { get; }
    public AsyncCommand RefreshCommand { get; }
    public IReadOnlyList<ToneForgePresetSummary> Choices { get; private set; } = [];
    public IReadOnlyList<PresetDifferenceRow> Rows { get; private set; } = [];
    public string Status => status;
    public string LibraryWarning { get; private set; } = "";
    public bool HasResult => result != null;

    public ToneForgePresetSummary? Left
    {
        get => left;
        set { if (left != value) { left = value; Raise(); Reset(); } }
    }

    public ToneForgePresetSummary? Right
    {
        get => right;
        set { if (right != value) { right = value; Raise(); Reset(); } }
    }

    public bool DifferencesOnly
    {
        get => differencesOnly;
        set
        {
            if (differencesOnly == value) return;
            differencesOnly = value;
            Raise();
            if (result != null) DisplayResult();
        }
    }

    internal void SetLibrary(ToneForgePresetLibraryView library)
    {
        Guid? leftId = left?.Id, rightId = right?.Id;
        Choices = library.Presets;
        Raise(nameof(Choices));
        Left = Choices.FirstOrDefault(item => item.Id == leftId);
        Right = Choices.FirstOrDefault(item => item.Id == rightId);
        LibraryWarning = library.UnreadableFileNames.Count == 0 ? ""
            : $"{library.UnreadableFileNames.Count} kayıt okunamadığı için listede gösterilmiyor.";
        Raise(nameof(LibraryWarning));
        Reset();
    }

    private void Reset(string? message = null)
    {
        result = null;
        Rows = [];
        status = message ?? (Choices.Count < 2 ? "Önce kütüphaneye iki ayrı preset kaydedin."
            : left == null || right == null ? "A ve B için kayıtlı birer preset seçin."
            : left.Id == right.Id ? "A ve B için farklı kayıtlar seçin."
            : "Ham değerleri görmek için Karşılaştır’a basın.");
        CompareCommand.RaiseCanExecuteChanged();
        RaiseOutput();
    }

    private Task CompareAsync()
    {
        if (left == null || right == null || left.Id == right.Id) return Task.CompletedTask;
        var a = store.Load(left.Id);
        var b = store.Load(right.Id);
        if (a.UpdatedAtUtc != left.UpdatedAtUtc || b.UpdatedAtUtc != right.UpdatedAtUtc)
        {
            Reset("Seçilen kayıtlardan biri değişti. Listeyi yenileyip yeniden karşılaştırın.");
            return Task.CompletedTask;
        }
        result = SnapshotComparison.Compare(SnapshotComparison.FromPreset(a), SnapshotComparison.FromPreset(b))
            .Select(difference => new PresetDifferenceRow(difference)).ToArray();
        DisplayResult();
        return Task.CompletedTask;
    }

    private void DisplayResult()
    {
        if (result == null) return;
        Rows = differencesOnly ? result.Where(row => row.Difference.Change != SnapshotChange.Unchanged).ToArray()
                               : result;
        int Count(SnapshotChange kind) => result.Count(row => row.Difference.Change == kind);
        status = result.Count == 0 ? "İki kayıtta da karşılaştırılacak ham değer yok."
            : $"{result.Count} alan   ·   {Count(SnapshotChange.Changed)} değişti   ·   " +
              $"{Count(SnapshotChange.Added)} eklendi   ·   {Count(SnapshotChange.Removed)} çıkarıldı   ·   " +
              $"{Count(SnapshotChange.Unchanged)} aynı   ·   {Count(SnapshotChange.Invalid)} geçersiz";
        if (result.Count > 0 && Rows.Count == 0) status += "   ·   Fark yok.";
        RaiseOutput();
    }

    internal void ShowError(Exception error) => Reset(error switch
    {
        FileNotFoundException or DirectoryNotFoundException => "Seçilen preset bulunamadı. Listeyi yenileyin.",
        InvalidDataException => "Preset dosyası geçersiz. Dosyayı kontrol edip listeyi yenileyin.",
        UnauthorizedAccessException => "Kayıtlara erişim izni yok. Klasör izinlerini kontrol edin.",
        _ => "Karşılaştırma yapılamadı. Kayıtları kontrol edip listeyi yenileyin."
    });

    private void RaiseOutput()
    {
        Raise(nameof(Rows));
        Raise(nameof(Status));
        Raise(nameof(HasResult));
    }

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
