using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>Checks for updates at startup and then every few hours.</summary>
public sealed partial class MainWindow
{
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromHours(6);
    private readonly DispatcherTimer _updateTimer = new() { Interval = UpdateInterval };
    private AppUpdate? _update;

    private async void StartUpdateChecks()
    {
        VersionItem.Content = $"Версия {AppVersion.Text}";
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesAsync();
        _updateTimer.Start();
        await CheckForUpdatesAsync();
        await Task.Delay(TimeSpan.FromSeconds(3)); // The previous program is still closing and holding its files.
        if (await Task.Run(_updater.CleanUp))
            ViewModel.Notify($"Программа обновлена до версии {AppVersion.Text}.", InfoBarSeverity.Success);
    }

    /// <summary>A quiet check: if there is no network, the user is not disturbed.</summary>
    private async Task CheckForUpdatesAsync()
    {
        try
        {
            ShowUpdate(await _updater.CheckAsync());
        }
        catch (ServiceException) { }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
        }
    }

    private void ShowUpdate(AppUpdate? update)
    {
        var isNew = update is not null && update.Version != _update?.Version;
        _update = update;
        UpdateBadge.Visibility = update is null ? Visibility.Collapsed : Visibility.Visible;
        VersionItem.Content = update is null ? $"Версия {AppVersion.Text}" : $"Обновить до {update.Version}";
        if (update is null)
            UpdateBar.IsOpen = false;
        else if (isNew) // A dismissed notice about the same version does not appear again.
        {
            UpdateBar.Message = $"Вышла новая версия {update.Version}. У вас {AppVersion.Text}.";
            UpdateBar.IsOpen = true;
        }
    }

    private async void OnOpenUpdate(object sender, RoutedEventArgs e) => await OpenUpdateAsync();

    private async Task OpenUpdateAsync()
    {
        var dialog = new UpdateDialog(_updater, _update, () => ViewModel.IsBusy) { XamlRoot = Root.XamlRoot };
        if (await dialog.RunAsync())
        {
            Restart();
            return;
        }
        if (dialog.Update is { } update)
            ShowUpdate(update);
    }

    private void Restart()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, Updater.ProgramName)) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            // The files are already new, so the old program must not keep running.
            ErrorLog.Write(ex);
        }
        Close();
    }
}
