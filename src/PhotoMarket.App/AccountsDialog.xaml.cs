using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>Ключи API, вход в Gmail и токен для обновлений.</summary>
public sealed partial class AccountsDialog : ContentDialog
{
    private readonly ISecrets _secrets;
    private readonly Gmail _gmail;
    private readonly WindowId _window;
    private readonly CancellationTokenSource _closed = new();

    public AccountsDialog(ISecrets secrets, Gmail gmail, WindowId window)
    {
        _secrets = secrets;
        _gmail = gmail;
        _window = window;
        InitializeComponent();
        Closed += (_, _) => _closed.Cancel(); // Вход в Google больше некому показать.
        ShowKeys();
        ShowMail();
    }

    private void ShowKeys()
    {
        Show(ClaudeKey, DeleteClaudeKey, Secret.ClaudeKey);
        Show(OpenAiKey, DeleteOpenAiKey, Secret.OpenAiKey);
        Show(GitHubToken, DeleteGitHubToken, Secret.GitHubToken);

        void Show(PasswordBox box, Button delete, Secret secret)
        {
            var saved = _secrets[secret] is not null;
            box.PlaceholderText = saved ? "Ключ сохранён. Вставьте новый, чтобы заменить" : "Вставьте ключ";
            delete.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShowMail(string? text = null)
    {
        var address = _gmail.Address;
        var hasClient = _secrets[Secret.GoogleClientId] is not null;
        MailStatus.Text = text ?? (address is not null ? $"Подключена почта: {address}"
            : hasClient ? "Файл клиента сохранён. Войдите в Google." : "Почта не подключена.");
        MailSetup.Visibility = address is null ? Visibility.Visible : Visibility.Collapsed;
        SignOut.Visibility = address is null ? Visibility.Collapsed : Visibility.Visible;
        PickClient.IsEnabled = SignOut.IsEnabled = true;
        SignIn.IsEnabled = hasClient;
    }

    private void OnSave(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        Save(ClaudeKey, Secret.ClaudeKey);
        Save(OpenAiKey, Secret.OpenAiKey);
        Save(GitHubToken, Secret.GitHubToken);

        void Save(PasswordBox box, Secret secret)
        {
            if (box.Password.Trim() is { Length: > 0 } key)
                _secrets[secret] = key;
        }
    }

    private void OnDeleteClaudeKey(object sender, RoutedEventArgs e) => Delete(Secret.ClaudeKey);

    private void OnDeleteOpenAiKey(object sender, RoutedEventArgs e) => Delete(Secret.OpenAiKey);

    private void OnDeleteGitHubToken(object sender, RoutedEventArgs e) => Delete(Secret.GitHubToken);

    private void Delete(Secret secret)
    {
        _secrets[secret] = null;
        ShowKeys();
    }

    private async void OnPickClient(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var file = await new FileOpenPicker(_window) { FileTypeFilter = { ".json" } }.PickSingleFileAsync();
        if (file is null)
            return null;
        var client = GoogleClient.Parse(await File.ReadAllTextAsync(file.Path));
        _secrets[Secret.GoogleClientId] = client.Id;
        _secrets[Secret.GoogleClientSecret] = client.Secret;
        return null;
    });

    private async void OnSignIn(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        MailStatus.Text = "Жду вход в браузере…";
        var client = new GoogleClient(_secrets[Secret.GoogleClientId] ?? "", _secrets[Secret.GoogleClientSecret] ?? "");
        await _gmail.SignInAsync(client,
            url => Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose(), _closed.Token);
        return null;
    });

    private async void OnSignOut(object sender, RoutedEventArgs e) => await RunAsync(async () =>
        await _gmail.SignOutAsync(_closed.Token)
            ? null
            : "Почта отключена здесь, но Google не подтвердил отзыв доступа. Отзовите его на странице myaccount.google.com/connections.");

    /// <param name="action">Возвращает текст для пользователя или null, если достаточно обычного состояния.</param>
    private async Task RunAsync(Func<Task<string?>> action)
    {
        PickClient.IsEnabled = SignIn.IsEnabled = SignOut.IsEnabled = false;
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
        ShowMail(text);
    }
}
