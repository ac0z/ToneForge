using System.Windows.Input;

namespace ToneForge.Desktop.ViewModels;

public sealed class AsyncCommand : ICommand
{
    private readonly Func<Task> execute;
    private readonly Func<bool> canExecute;
    private readonly Action<Exception> onError;

    public AsyncCommand(Func<Task> execute, Func<bool> canExecute, Action<Exception> onError)
    {
        this.execute = execute;
        this.canExecute = canExecute;
        this.onError = onError;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute();

    public async void Execute(object? parameter) => await ExecuteAsync();

    // Exposed as Task so UI state transitions can be checked without races.
    public async Task ExecuteAsync()
    {
        if (!CanExecute(null)) return;
        try { await execute(); }
        catch (Exception ex) { onError(ex); }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
