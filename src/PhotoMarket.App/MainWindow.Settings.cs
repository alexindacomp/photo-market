using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>The settings in the menu. Pages are created on first use and kept, so a download goes on when another page is open.</summary>
public sealed partial class MainWindow
{
    private const string GoogleTitle = "Google";
    private const string KeysTitle = "Ключи API";

    private GoogleView? _googlePage;
    private ApiKeysView? _keysPage;
    private AssistantsView? _assistantsPage;
    private ModelsView? _modelsPage;
    private UpdateView? _updatePage;

    /// <returns>false if the menu item is not a settings page.</returns>
    private bool OpenSettings(object? item)
    {
        if (ReferenceEquals(item, GoogleItem))
        {
            _googlePage ??= new GoogleView(_secrets, _gmail, _google, AppWindow.Id);
            _googlePage.Refresh();
            Settings.Show(GoogleTitle, "Отправка писем через Gmail, файлы с Google Диска и из Google Фото.", _googlePage);
        }
        else if (ReferenceEquals(item, KeysItem))
        {
            _keysPage ??= new ApiKeysView(_secrets);
            _keysPage.Refresh();
            Settings.Show(KeysTitle, "Нужны только для кнопки «Попросить Claude» и изменения фото по описанию. Остальное работает без ключей.", _keysPage);
        }
        else if (ReferenceEquals(item, AssistantsItem))
        {
            _assistantsPage ??= new AssistantsView(GetServerEnvironment());
            Settings.Show("Claude и ChatGPT", "Подключите программу к Claude или ChatGPT на этом компьютере и просите прямо в чате: «сожми фото за вчера», «убери фон». Ключ API не нужен.", _assistantsPage);
        }
        else if (ReferenceEquals(item, ModelsItem))
        {
            _modelsPage ??= new ModelsView(_models);
            _modelsPage.Refresh();
            Settings.Show("AI-модели", "Версии моделей для работы с фото: скачать, обновить, откатить или удалить.", _modelsPage);
        }
        else if (ReferenceEquals(item, UpdateItem))
        {
            _updatePage ??= CreateUpdatePage();
            Settings.Show("Обновления", "Программа сама проверяет новые версии при запуске и каждые 6 часов.", _updatePage);
            _ = _updatePage.OpenAsync(_update);
        }
        else
        {
            return false;
        }
        return true;
    }

    /// <summary>Asks for a key in the middle of a task.</summary>
    private async Task ShowKeyAsync(Secret secret)
    {
        var page = new ApiKeysView(_secrets, secret);
        var dialog = new SettingsDialog(KeysTitle, page) { XamlRoot = Root.XamlRoot };
        page.Saved += dialog.Hide;
        await dialog.ShowAsync();
    }

    /// <summary>Asks to set up Google in the middle of a task.</summary>
    /// <param name="isReady">Whether the task can go on. The window closes by itself then.</param>
    private async Task ShowGoogleAsync(Func<bool> isReady)
    {
        var page = new GoogleView(_secrets, _gmail, _google, AppWindow.Id);
        var dialog = new SettingsDialog(GoogleTitle, page) { XamlRoot = Root.XamlRoot };
        var open = true;
        page.Changed += () =>
        {
            if (open && isReady())
                dialog.Hide();
        };
        await dialog.ShowAsync();
        open = false;
        page.Abandon();
    }
}
