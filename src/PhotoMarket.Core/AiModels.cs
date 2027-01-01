namespace PhotoMarket.Core;

/// <param name="Url">Адрес с номером версии в пути, поэтому файл по нему не меняется.</param>
public sealed record AiModel(string FileName, Uri Url, long Size, string Sha256);

/// <summary>Хранит модели на диске. В саму программу они не входят: скачиваются по кнопке, когда понадобятся.</summary>
public sealed class AiModelStore(string folder, HttpMessageHandler? handler = null)
{
    public static string DefaultFolder =>
        Environment.GetEnvironmentVariable("PHOTOMARKET_MODELS") is { Length: > 0 } custom ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhotoMarket", "models");

    public string PathOf(AiModel model) => Path.Combine(folder, model.FileName);

    public bool IsInstalled(AiModel model) => new FileInfo(PathOf(model)) is { Exists: true } file && file.Length == model.Size;

    /// <summary>Скачивает модель и сверяет хеш: файл с другим содержимым не сохраняется.</summary>
    /// <param name="progress">Доля от 0 до 1.</param>
    public async Task DownloadAsync(AiModel model, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, model.Url);
            await VerifiedDownload.SaveAsync(handler, request, PathOf(model), model.Size, model.Sha256, progress, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or InvalidDataException)
        {
            throw new MediaProcessingException($"Не удалось скачать модель. {ex.Message}", ex);
        }
    }
}