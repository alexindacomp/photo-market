using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>Shows what is new and installs the update.</summary>
public sealed partial class UpdateDialog : ContentDialog
{
    private readonly Updater _updater;
    private readonly Func<bool> _isBusy;
    private readonly CancellationTokenSource _closed = new();
    private AppUpdate? _update;
    private bool _installed;
    private Task _work = Task.CompletedTask;

    /// <param name="update">A version already found, or null to let the window check by itself.</param>
    /// <param name="isBusy">Whether the program is doing work that a restart would interrupt.</param>
    public UpdateDialog(Updater updater, AppUpdate? update, Func<bool> isBusy)
    {
        _updater = updater;
        _update = update;
        _isBusy = isBusy;
        InitializeComponent();
        Installed.Text = $"Установлена версия {AppVersion.Text}";
    }

    /// <summary>The version found, so that the main window can show it after this one is closed.</summary>
    public AppUpdate? Update => _update;

    /// <returns>true if the update is installed and the program has to be restarted.</returns>
    public async Task<bool> RunAsync()
    {
        if (_update is null)
            _work = GuardAsync(CheckAsync);
        else
            ShowUpdate(_update);
        await ShowAsync();
        _closed.Cancel();
        await _work;
        return _installed;
    }

    private async Task CheckAsync()
    {
        ShowProgress("Проверяю обновления…", unknown: true);
        _update = await _updater.CheckAsync(_closed.Token);
        if (_update is null)
            ShowStatus("У вас последняя версия.");
        else
            ShowUpdate(_update);
    }

    private async Task InstallAsync(AppUpdate update)
    {
        IsPrimaryButtonEnabled = false;
        ShowProgress($"Скачиваю версию {update.Version}…", unknown: false);
        await _updater.InstallAsync(update, new Progress<double>(f =>
        {
            Progress.Value = f;
            if (f >= 1)
                Status.Text = "Заменяю файлы…";
        }), _closed.Token);
        _installed = true;
        Hide();
    }

    private void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // The window will close when the update is installed.
        if (_update is not { } update || !_work.IsCompleted)
            return;
        if (_isBusy())
            Status.Text = "Дождитесь окончания текущей операции: для обновления программа перезапустится.";
        else
            _work = GuardAsync(() => InstallAsync(update));
    }

    private async Task GuardAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException) { }
        catch (ServiceException ex)
        {
            ShowStatus(ex.Message);
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            ShowStatus($"Непредвиденная ошибка. Подробности в {ErrorLog.FilePath}");
        }
        IsPrimaryButtonEnabled = true;
    }

    private void ShowUpdate(AppUpdate update)
    {
        ShowStatus($"Доступна версия {update.Version} ({FileSize.Format(update.Size)})");
        PrimaryButtonText = "Обновить и перезапустить";
        Notes.Text = update.Notes;
        NotesPanel.Visibility = update.Notes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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
