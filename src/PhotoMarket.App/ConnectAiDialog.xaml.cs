using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;
using Windows.Storage;

namespace PhotoMarket.App;

public sealed partial class ConnectAiDialog : ContentDialog
{
    private readonly string _server = Path.Combine(AppContext.BaseDirectory, ClaudeExtension.ServerFileName);
    private readonly Dictionary<string, string> _environment;

    public ConnectAiDialog(Dictionary<string, string> environment)
    {
        InitializeComponent();
        _environment = environment;
        Command.Text = _server;
        if (File.Exists(_server))
            return;
        CreateButton.IsEnabled = CopyButton.IsEnabled = false;
        ShowStatus($"Рядом с программой нет {ClaudeExtension.ServerFileName}. Соберите программу через publish.ps1.");
    }

    private async void OnCreateExtension(object sender, RoutedEventArgs e)
    {
        CreateButton.IsEnabled = false;
        ShowStatus("Создаю файл…");
        try
        {
            var target = Path.Combine(UserDataPaths.GetDefault().Downloads, "PhotoMarket.mcpb");
            await Task.Run(() => ClaudeExtension.Create(AppContext.BaseDirectory, target, _environment));
            ShowStatus($"Готово: {target}");
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\""))?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException or System.ComponentModel.Win32Exception)
        {
            ShowStatus($"Не удалось создать файл. {ex.Message}");
        }
        CreateButton.IsEnabled = true;
    }

    private async void OnCopyCommand(object sender, RoutedEventArgs e)
    {
        try
        {
            await FileSharing.CopyTextAsync(_server);
            ShowStatus("Команда скопирована.");
        }
        catch (COMException ex)
        {
            ShowStatus($"Не удалось скопировать. {ex.Message}");
        }
    }

    private void ShowStatus(string text)
    {
        Status.Text = text;
        Status.Visibility = Visibility.Visible;
    }
}
