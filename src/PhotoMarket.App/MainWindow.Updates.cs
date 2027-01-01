using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>Проверка обновлений при запуске и дальше каждые несколько часов.</summary>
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
        await Task.Delay(TimeSpan.FromSeconds(3)); // Прежняя программа ещё закрывается и держит свои файлы.
        if (await Task.Run(_updater.CleanUp))
            ViewModel.Notify($"Программа обновлена до версии {AppVersion.Text}.", InfoBarSeverity.Success);
    }

    /// <summary>Тихая проверка: если сети нет, пользователя не беспокоит.</summary>
    private async Task CheckForUpdatesAsync()
    {
        try
        {
            ShowUpdate(await _updater.CheckAsync());
        }
        catch (UpdateAccessException ex)
        {
            VersionItem.Content = "Включить обновления";
            if (ex.HasToken)
                ShowUpdateBar(ex.Message, InfoBarSeverity.Warning);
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
        else if (isNew) // Закрытое уведомление о той же версии снова не появляется.
            ShowUpdateBar($"Вышла новая версия {update.Version}. У вас {AppVersion.Text}.", InfoBarSeverity.Informational);
    }

    private void ShowUpdateBar(string text, InfoBarSeverity severity)
    {
        UpdateBar.Message = text;
        UpdateBar.Severity = severity;
        UpdateBar.IsOpen = true;
    }

    private async void OnOpenUpdate(object sender, RoutedEventArgs e) => await OpenUpdateAsync();

    private async Task OpenUpdateAsync()
    {
        var dialog = new UpdateDialog(_updater, _update, () => ViewModel.IsBusy) { XamlRoot = Root.XamlRoot };
        var outcome = await dialog.RunAsync();
        if (outcome == UpdateOutcome.Installed)
        {
            Restart();
            return;
        }
        if (dialog.Update is { } update)
            ShowUpdate(update);
        if (outcome == UpdateOutcome.TokenNeeded)
            await ShowAccountsAsync();
    }

    private void Restart()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, Updater.ProgramName)) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            // Файлы уже новые, поэтому работать дальше в старой программе нельзя.
            ErrorLog.Write(ex);
        }
        Close();
    }
}
