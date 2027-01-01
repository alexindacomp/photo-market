using Microsoft.UI.Xaml.Controls;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>Downloaded AI models: switching to another version and deleting.</summary>
public sealed partial class ModelsDialog : ContentDialog
{
    private readonly AiModelStore _store;
    private readonly List<ModelCard> _cards = [];
    private CancellationTokenSource? _download;

    public ModelsDialog(AiModelStore store)
    {
        _store = store;
        InitializeComponent();
        foreach (var model in AiModels.All)
        {
            var card = new ModelCard(model);
            card.Chosen += OnChosen;
            card.Cancelled += _ => _download?.Cancel();
            card.Deleted += OnDeleted;
            _cards.Add(card);
            (model.Kind switch
            {
                AiModelKind.Background => BackgroundVersions,
                AiModelKind.Enhancement => EnhancementVersions,
                _ => ObjectsVersions,
            }).Children.Add(card);
        }
        Closed += (_, _) => _download?.Cancel();
        Update();
    }

    private void Update()
    {
        foreach (var card in _cards)
        {
            var current = _store.Current(card.Model.Kind);
            card.Show(_store.IsInstalled(card.Model), _store.IsInstalled(current) ? current : null, _download is null);
        }
        var installed = AiModels.All.Where(_store.IsInstalled).ToList();
        Summary.Text = installed.Count == 0
            ? "Пока ничего не скачано. Модель скачивается при первом использовании инструмента или кнопкой ниже."
            : $"Скачано моделей: {installed.Count}, на диске {FileSize.Format(installed.Sum(m => m.Size))}.";
    }

    private async void OnChosen(ModelCard card)
    {
        if (_download is not null)
            return;
        Failure.IsOpen = false;
        using var download = _download = new CancellationTokenSource();
        try
        {
            if (!_store.IsInstalled(card.Model))
            {
                Update();
                card.ShowDownload(0);
                await _store.DownloadAsync(card.Model, new Progress<double>(f =>
                {
                    if (ReferenceEquals(_download, download))
                        card.ShowDownload(f);
                }), download.Token);
            }
            _store.Use(card.Model);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is MediaProcessingException or IOException or UnauthorizedAccessException)
        {
            ShowFailure(ex.Message);
        }
        finally
        {
            _download = null;
            Update();
        }
    }

    private void OnDeleted(ModelCard card)
    {
        Failure.IsOpen = false;
        try
        {
            _store.Delete(card.Model);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowFailure($"Не удалось удалить файл модели. {ex.Message}");
        }
        Update();
    }

    private void ShowFailure(string text)
    {
        Failure.Message = text;
        Failure.IsOpen = true;
    }
}
