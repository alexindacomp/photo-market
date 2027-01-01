using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

public sealed partial class BluetoothDialog : ContentDialog
{
    private readonly ObexReceiver _obex;
    private readonly List<string> _received = [];

    public BluetoothDialog(Sandbox sandbox)
    {
        InitializeComponent();
        _obex = new ObexReceiver(sandbox);
        _obex.Received += result => DispatcherQueue.TryEnqueue(() => OnReceived(result));
        _obex.Progress += (name, fraction) => DispatcherQueue.TryEnqueue(() => OnProgress(name, fraction));
    }

    /// <summary>Shows the window and returns the paths of the received files.</summary>
    public async Task<IReadOnlyList<string>> RunAsync()
    {
        Status.Text = "Включаю приём…";
        var closed = ShowAsync();
        BluetoothReceiver? receiver = null;
        try
        {
            receiver = await BluetoothReceiver.StartAsync(_obex);
            Status.Text = "Жду файлы";
        }
        catch (ServiceException ex)
        {
            Status.Text = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            Status.Text = $"Не удалось включить приём. Подробности в {ErrorLog.FilePath}";
        }
        await closed;
        receiver?.Dispose();
        return _received;
    }

    private void OnProgress(string name, double? fraction)
    {
        Status.Text = $"Принимаю: {name}";
        Transfer.Visibility = Visibility.Visible;
        Transfer.IsIndeterminate = fraction is null;
        Transfer.Value = fraction ?? 0;
    }

    private void OnReceived(ImportResult result)
    {
        Transfer.Visibility = Visibility.Collapsed;
        if (result.Path is { } path)
            _received.Add(path);
        var name = Path.GetFileName(result.Source);
        Status.Text = result.Status switch
        {
            ImportStatus.Failed => $"Не принят {name}: {result.Error}",
            ImportStatus.Duplicate => $"Уже есть в сендбоксе: {name}",
            _ => $"Принято: {_received.Count}. Последний файл: {name}",
        };
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            Status.Text = $"Не удалось открыть параметры. {ex.Message}";
        }
    }
}
