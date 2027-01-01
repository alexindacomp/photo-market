using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>Access to Gmail, Google Drive and Google Photos, with instructions for setting it up.</summary>
public sealed partial class GoogleView : UserControl
{
    private const string NotRevoked =
        "Здесь доступ удалён, но Google не подтвердил его отзыв. Отзовите его на странице myaccount.google.com/connections.";

    private readonly ISecrets _secrets;
    private readonly Gmail _gmail;
    private readonly GoogleFiles _google;
    private readonly WindowId _window;
    private CancellationTokenSource? _work;

    public GoogleView(ISecrets secrets, Gmail gmail, GoogleFiles google, WindowId window)
    {
        _secrets = secrets;
        _gmail = gmail;
        _google = google;
        _window = window;
        InitializeComponent();
        ShowGoogle();
        PersonalGuide.IsExpanded = GoogleClient.From(secrets) is null;
    }

    /// <summary>The client or the sign-in has changed.</summary>
    public event Action? Changed;

    /// <summary>Shows what was changed in another place.</summary>
    public void Refresh()
    {
        if (_work is null)
            ShowGoogle();
    }

    /// <summary>There is no one left to show the Google sign-in to.</summary>
    public void Abandon() => _work?.Cancel();

    private void ShowGoogle()
    {
        var address = _gmail.Address;
        var hasClient = GoogleClient.From(_secrets) is not null;
        ClientStatus.Text = hasClient ? "Файл клиента сохранён, он общий для почты, Диска и Фото. Если выберете другой, войти нужно будет заново." : "Один раз создайте клиент по инструкции ниже и выберите его файл, и заработают все три сервиса.";
        MailStatus.Text = address is not null ? $"Подключена почта: {address}" : hasClient ? "Войдите, чтобы отправлять письма." : "Сначала выберите файл клиента.";
        PhotosStatus.Text = _google.IsPhotosConnected ? "Google Фото подключены. Google Диск спрашивает доступ каждый раз."
            : hasClient ? "Всё готово. Нажмите «Добавить» и выберите Google Диск или Google Фото." : "Сначала выберите файл клиента.";
        CancelSignIn.Visibility = Visibility.Collapsed;
        SignIn.Visibility = address is null ? Visibility.Visible : Visibility.Collapsed;
        SignOut.Visibility = address is null ? Visibility.Collapsed : Visibility.Visible;
        DisconnectPhotos.Visibility = _google.IsPhotosConnected ? Visibility.Visible : Visibility.Collapsed;
        PickClient.IsEnabled = SignOut.IsEnabled = DisconnectPhotos.IsEnabled = true;
        SignIn.IsEnabled = hasClient;
    }

    private async void OnPickClient(object sender, RoutedEventArgs e) => await RunAsync(ClientStatus, async _ =>
    {
        var file = await new FileOpenPicker(_window) { FileTypeFilter = { ".json" } }.PickSingleFileAsync();
        if (file is null)
            return null;
        GoogleClient.Parse(await File.ReadAllTextAsync(file.Path)).Save(_secrets);
        return null;
    });

    private async void OnSignIn(object sender, RoutedEventArgs e) => await RunAsync(MailStatus, async ct =>
    {
        MailStatus.Text = "Жду вход в браузере… " + GoogleHelp.TestUsers;
        CancelSignIn.Visibility = Visibility.Visible;
        await _gmail.SignInAsync(GoogleClient.From(_secrets)!,
            url => Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose(), ct);
        return null;
    });

    private void OnCancelSignIn(object sender, RoutedEventArgs e) => Abandon();

    private async void OnSignOut(object sender, RoutedEventArgs e) => await RunAsync(MailStatus, async ct =>
        await _gmail.SignOutAsync(ct)
            ? null
            : NotRevoked);

    private async void OnDisconnectPhotos(object sender, RoutedEventArgs e) => await RunAsync(PhotosStatus, async ct =>
        await _google.DisconnectPhotosAsync(ct) ? null : NotRevoked);

    /// <param name="status">Where to show the text.</param>
    /// <param name="action">Returns text for the user, or null if the usual status is enough.</param>
    private async Task RunAsync(TextBlock status, Func<CancellationToken, Task<string?>> action)
    {
        PickClient.IsEnabled = SignIn.IsEnabled = SignOut.IsEnabled = DisconnectPhotos.IsEnabled = false;
        using var work = _work = new CancellationTokenSource();
        string? text = null;
        try
        {
            text = await action(work.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ServiceException or IOException or UnauthorizedAccessException or COMException or Win32Exception)
        {
            text = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            text = $"Непредвиденная ошибка. Подробности в {ErrorLog.FilePath}";
        }
        _work = null;
        ShowGoogle();
        if (text is not null)
            status.Text = text;
        Changed?.Invoke();
    }
}
