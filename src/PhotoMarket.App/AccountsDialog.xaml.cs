using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>API keys and access to Google.</summary>
public sealed partial class AccountsDialog : ContentDialog
{
    private const string NotRevoked =
        "Здесь доступ удалён, но Google не подтвердил его отзыв. Отзовите его на странице myaccount.google.com/connections.";

    private readonly ISecrets _secrets;
    private readonly Gmail _gmail;
    private readonly GoogleFiles _google;
    private readonly WindowId _window;
    private readonly CancellationTokenSource _closed = new();

    public AccountsDialog(ISecrets secrets, Gmail gmail, GoogleFiles google, WindowId window)
    {
        _secrets = secrets;
        _gmail = gmail;
        _google = google;
        _window = window;
        InitializeComponent();
        Closed += (_, _) => _closed.Cancel(); // There is no one left to show the Google sign-in to.
        ShowKeys();
        ShowGoogle();
    }

    private void ShowKeys()
    {
        Show(ClaudeKey, DeleteClaudeKey, Secret.ClaudeKey);
        Show(OpenAiKey, DeleteOpenAiKey, Secret.OpenAiKey);

        void Show(PasswordBox box, Button delete, Secret secret)
        {
            var saved = _secrets[secret] is not null;
            box.PlaceholderText = saved ? "Ключ сохранён. Вставьте новый, чтобы заменить" : "Вставьте ключ";
            delete.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShowGoogle()
    {
        var address = _gmail.Address;
        var hasClient = GoogleClient.From(_secrets) is not null;
        ClientStatus.Text = hasClient ? "Файл клиента сохранён." : "Один раз настройте доступ, и заработают все три сервиса.";
        MailStatus.Text = address is not null ? $"Подключена почта: {address}" : hasClient ? "Войдите, чтобы отправлять письма." : "Сначала выберите файл клиента.";
        PhotosStatus.Text = _google.IsPhotosConnected ? "Google Фото подключены. Google Диск спрашивает доступ каждый раз."
            : hasClient ? "Всё готово. Нажмите «Добавить» и выберите Google Диск или Google Фото." : "Сначала выберите файл клиента.";
        SignIn.Visibility = address is null ? Visibility.Visible : Visibility.Collapsed;
        SignOut.Visibility = address is null ? Visibility.Collapsed : Visibility.Visible;
        DisconnectPhotos.Visibility = _google.IsPhotosConnected ? Visibility.Visible : Visibility.Collapsed;
        PickClient.IsEnabled = SignOut.IsEnabled = DisconnectPhotos.IsEnabled = true;
        SignIn.IsEnabled = hasClient;
    }

    private void OnSave(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        Save(ClaudeKey, Secret.ClaudeKey);
        Save(OpenAiKey, Secret.OpenAiKey);

        void Save(PasswordBox box, Secret secret)
        {
            if (box.Password.Trim() is { Length: > 0 } key)
                _secrets[secret] = key;
        }
    }

    private void OnDeleteClaudeKey(object sender, RoutedEventArgs e) => Delete(Secret.ClaudeKey);

    private void OnDeleteOpenAiKey(object sender, RoutedEventArgs e) => Delete(Secret.OpenAiKey);

    private void Delete(Secret secret)
    {
        _secrets[secret] = null;
        ShowKeys();
    }

    private async void OnPickClient(object sender, RoutedEventArgs e) => await RunAsync(ClientStatus, async () =>
    {
        var file = await new FileOpenPicker(_window) { FileTypeFilter = { ".json" } }.PickSingleFileAsync();
        if (file is null)
            return null;
        var client = GoogleClient.Parse(await File.ReadAllTextAsync(file.Path));
        _secrets[Secret.GoogleClientId] = client.Id;
        _secrets[Secret.GoogleClientSecret] = client.Secret;
        return null;
    });

    private async void OnSignIn(object sender, RoutedEventArgs e) => await RunAsync(MailStatus, async () =>
    {
        MailStatus.Text = "Жду вход в браузере… " + GoogleHelp.TestUsers + " Затем закройте это окно, откройте снова и войдите.";
        await _gmail.SignInAsync(GoogleClient.From(_secrets)!,
            url => Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose(), _closed.Token);
        return null;
    });

    private async void OnSignOut(object sender, RoutedEventArgs e) => await RunAsync(MailStatus, async () =>
        await _gmail.SignOutAsync(_closed.Token)
            ? null
            : NotRevoked);

    private async void OnDisconnectPhotos(object sender, RoutedEventArgs e) => await RunAsync(PhotosStatus, async () =>
        await _google.DisconnectPhotosAsync(_closed.Token) ? null : NotRevoked);

    /// <param name="status">Where to show the text.</param>
    /// <param name="action">Returns text for the user, or null if the usual status is enough.</param>
    private async Task RunAsync(TextBlock status, Func<Task<string?>> action)
    {
        PickClient.IsEnabled = SignIn.IsEnabled = SignOut.IsEnabled = DisconnectPhotos.IsEnabled = false;
        string? text;
        try
        {
            text = await action();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is ServiceException or IOException or UnauthorizedAccessException or COMException or Win32Exception)
        {
            text = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            text = $"Непредвиденная ошибка. Подробности в {ErrorLog.FilePath}";
        }
        ShowGoogle();
        if (text is not null)
            status.Text = text;
    }
}
