using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using ToneForge.Desktop.ViewModels;

namespace ToneForge.Desktop;

public partial class MainWindow : Window
{
    private bool closeReady;
    private Task? closeTask;

    public MainWindow()
    {
        InitializeComponent();
        Closing += OnClosing;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closeReady) return;
        // Every close request stays cancelled until the one shared shutdown
        // actually completes, including repeated window-close gestures.
        e.Cancel = true;
        closeTask ??= FinishCloseAsync();
    }

    private async Task FinishCloseAsync()
    {
        try
        {
            if (DataContext is MainViewModel viewModel)
                await viewModel.ShutdownAsync();
            closeReady = true;
            // A completed Task may resume inline while WPF is still raising
            // Closing. Queue the second Close after that event has returned.
            _ = Dispatcher.BeginInvoke(new Action(Close), DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Oturum güvenli biçimde kapatılamadı: " + ex.Message,
                "TONEFORGE · Kapanış hatası", MessageBoxButton.OK, MessageBoxImage.Error);
            closeTask = null;
        }
    }
}
