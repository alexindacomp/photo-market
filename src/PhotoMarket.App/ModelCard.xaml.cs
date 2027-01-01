using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>One version of an AI model: what it is, whether it is downloaded and what can be done with it.</summary>
public sealed partial class ModelCard : UserControl
{
    private bool _isDownloading;

    public ModelCard(AiModel model)
    {
        InitializeComponent();
        Model = model;
        TitleText.Text = $"{model.Name} · {model.Released.Year}";
        DescriptionText.Text = model.Description;
        AutomationProperties.SetName(DeleteButton, $"Удалить {model.Name}");
    }

    public AiModel Model { get; }

    /// <summary>The user wants this version. It may have to be downloaded first.</summary>
    public event Action<ModelCard>? Chosen;
    public event Action<ModelCard>? Cancelled;
    public event Action<ModelCard>? Deleted;

    /// <param name="current">The version in use, or null if no version of this kind is downloaded.</param>
    public void Show(bool isInstalled, AiModel? current, bool isEnabled)
    {
        _isDownloading = false;
        var isCurrent = Model == current;
        ActiveBadge.Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed;
        DetailsText.Text = $"{(isInstalled ? "Скачана" : "Не скачана")} · {FileSize.Format(Model.Size)} · {Model.Url.Host} · {Model.License}";
        MainButton.Visibility = isCurrent ? Visibility.Collapsed : Visibility.Visible;
        SetMain(current is null ? "Скачать"
            : Model.Released > current.Released ? "Обновить"
            : Model.Released < current.Released ? "Откатить"
            : "Перейти", isEnabled);
        DeleteButton.Visibility = isInstalled ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.IsEnabled = isEnabled;
        Progress.Visibility = Visibility.Collapsed;
    }

    public void ShowDownload(double fraction)
    {
        _isDownloading = true;
        SetMain("Отменить", true);
        Progress.Visibility = Visibility.Visible;
        Progress.Value = fraction;
        DetailsText.Text = $"Скачивается: {fraction:P0} из {FileSize.Format(Model.Size)}";
    }

    private void SetMain(string text, bool isEnabled)
    {
        MainButton.Content = text;
        MainButton.IsEnabled = isEnabled;
        AutomationProperties.SetName(MainButton, $"{text}: {Model.Name}");
    }

    private void OnMain(object sender, RoutedEventArgs e) => (_isDownloading ? Cancelled : Chosen)?.Invoke(this);

    private void OnDelete(object sender, RoutedEventArgs e) => Deleted?.Invoke(this);
}
