using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

internal static class ModelQuestion
{
    /// <summary>Asks for permission to download a model.</summary>
    public static async Task<bool> AskAsync(XamlRoot root, AiModel model) => await new ContentDialog
    {
        XamlRoot = root,
        Title = "Скачать модель?",
        Content = new TextBlock
        {
            Text = $"Для этого инструмента нужна модель: {FileSize.Format(model.Size)} с сайта {model.Url.Host}. "
                + "Она скачивается один раз. Фото обрабатываются на этом компьютере и никуда не отправляются.",
            TextWrapping = TextWrapping.Wrap,
        },
        PrimaryButtonText = "Скачать",
        CloseButtonText = "Отмена",
        DefaultButton = ContentDialogButton.Primary,
    }.ShowAsync() == ContentDialogResult.Primary;
}
