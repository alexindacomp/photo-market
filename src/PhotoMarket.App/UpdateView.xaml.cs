using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>Shows what is new and installs the update.</summary>
public sealed partial class UpdateView : UserControl
{
    private readonly Updater _updater;
    private readonly Func<bool> _isBusy;
    private readonly Func<bool> _isOpen;
    private AppUpdate? _update;
    private bool _installed;
    private bool _working;

    /// <param name="isBusy">Whether the program is doing work that a restart would interrupt.</param>
    /// <param name="isOpen">Whether the user is looking at this page. IsLoaded does not tell: a hidden page stays loaded.</param>
    public UpdateView(Updater updater, Func<bool> isBusy, Func<bool> isOpen)
    {
        _updater = updater;
        _isBusy = isBusy;
        _isOpen = isOpen;
        InitializeComponent();
        Installed.Text = $"Установлена версия {AppVersion.Text}";
    }

    /// <summary>The result of a check, so that the menu can show it too.</summary>
    public event Action<AppUpdate?>? Checked;

    /// <summary>The new files are in place and nothing prevents a restart.</summary>
    public event Action? RestartRequested;

    /// <summary>The new files are in place, but the user is doing something else.</summary>
    public event Action? RestartPostponed;

    /// <param name="update">A version already found, or null to check now.</param>
    public async Task OpenAsync(AppUpdate? update)
    {
        if (_working || _installed)
            return;
        if (update is null)
            await CheckAsync();
        else
            ShowUpdate(update);
    }

    private async void OnCheck(object sender, RoutedEventArgs e) => await CheckAsync();

    private Task CheckAsync() => RunAsync(async () =>
    {
        ShowProgress("Проверяю обновления…", unknown: true);
        var update = await _updater.CheckAsync();
        if (update is null)
        {
            _update = null;
            Notes.Visibility = MainButton.Visibility = Visibility.Collapsed;
            ShowStatus("У вас последняя версия.");
        }
        else
        {
            ShowUpdate(update);
        }
        Checked?.Invoke(update);
    });

    private async void OnMain(object sender, RoutedEventArgs e)
    {
        if (_isBusy())
            Status.Text = "Дождитесь окончания текущей операции: для обновления программа перезапустится.";
        else if (_installed)
            RestartRequested?.Invoke();
        else if (_update is { } update)
            await RunAsync(() => InstallAsync(update));
    }

    private async Task InstallAsync(AppUpdate update)
    {
        ShowProgress($"Скачиваю версию {update.Version}…", unknown: false);
        await _updater.InstallAsync(update, new Progress<double>(f =>
        {
            if (_installed)
                return;
            Progress.Value = f;
            if (f >= 1)
                Status.Text = "Заменяю файлы…";
        }), CancellationToken.None);
        _installed = true;
        MainButton.Content = "Перезапустить";
        CheckButton.Visibility = Visibility.Collapsed;
        ShowStatus($"Версия {update.Version} установлена. Она заработает после перезапуска.");
        if (_isOpen() && !_isBusy())
            RestartRequested?.Invoke();
        else
            RestartPostponed?.Invoke();
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_working)
            return;
        _working = true;
        MainButton.IsEnabled = CheckButton.IsEnabled = false;
        try
        {
            await action();
        }
        catch (ServiceException ex)
        {
            ShowStatus(ex.Message);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            ShowStatus($"Непредвиденная ошибка. Подробности в {ErrorLog.FilePath}");
        }
        _working = false;
        MainButton.IsEnabled = CheckButton.IsEnabled = true;
    }

    private void ShowUpdate(AppUpdate update)
    {
        _update = update;
        ShowStatus($"Доступна версия {update.Version} ({FileSize.Format(update.Size)})");
        MainButton.Content = "Обновить и перезапустить";
        MainButton.Visibility = Visibility.Visible;
        Notes.Text = update.Notes;
        Notes.Visibility = update.Notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowStatus(string text)
    {
        Status.Text = text;
        Progress.Visibility = Visibility.Collapsed;
    }

    private void ShowProgress(string text, bool unknown)
    {
        Status.Text = text;
        Progress.IsIndeterminate = unknown;
        Progress.Value = 0;
        Progress.Visibility = Visibility.Visible;
    }
}
