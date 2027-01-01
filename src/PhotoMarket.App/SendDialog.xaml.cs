using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

public enum SendTarget { Telegram, WhatsApp, Viber, Gmail, Phone, Clipboard, Other }

/// <summary>Asks where to send the selected files.</summary>
public sealed partial class SendDialog : ContentDialog
{
    private SendTarget? _target;

    public SendDialog(IReadOnlyList<MediaItem> files, Messengers messengers)
    {
        InitializeComponent();
        var size = FileSize.Format(files.Sum(f => f.Size));
        Summary.Text = files.Count == 1 ? $"{files[0].Name} · {size}" : $"Файлов: {files.Count} · {size}";
        Loaded += async (_, _) =>
        {
            await ShowStateAsync(Telegram, Messenger.Telegram, "через сайт");
            await ShowStateAsync(WhatsApp, Messenger.WhatsApp, "через сайт");
            await ShowStateAsync(Viber, Messenger.Viber, "не установлен");
        };

        async Task ShowStateAsync(SendTile tile, Messenger messenger, string otherwise)
        {
            var installed = await messengers.IsInstalledAsync(messenger);
            tile.Hint = installed ? "" : otherwise;
            tile.IsEnabled = installed || messenger != Messenger.Viber; // Viber has no site to open instead.
        }
    }

    /// <summary>Returns null if the user closed the window.</summary>
    public async Task<SendTarget?> AskAsync()
    {
        await ShowAsync();
        return _target;
    }

    private void OnTelegram(object sender, RoutedEventArgs e) => Choose(SendTarget.Telegram);

    private void OnWhatsApp(object sender, RoutedEventArgs e) => Choose(SendTarget.WhatsApp);

    private void OnViber(object sender, RoutedEventArgs e) => Choose(SendTarget.Viber);

    private void OnGmail(object sender, RoutedEventArgs e) => Choose(SendTarget.Gmail);

    private void OnPhone(object sender, RoutedEventArgs e) => Choose(SendTarget.Phone);

    private void OnCopy(object sender, RoutedEventArgs e) => Choose(SendTarget.Clipboard);

    private void OnOther(object sender, RoutedEventArgs e) => Choose(SendTarget.Other);

    private void Choose(SendTarget target)
    {
        _target = target;
        Hide();
    }
}
