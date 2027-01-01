namespace PhotoMarket.Core;

/// <param name="Url">An address with the revision in its path, so the file behind it never changes.</param>
public sealed record AiModel(string FileName, Uri Url, long Size, string Sha256);

/// <summary>Keeps models on disk. They are not part of the program: they are downloaded on request when needed.</summary>
public sealed class AiModelStore(string folder, HttpMessageHandler? handler = null)
{
    public static string DefaultFolder =>
        Environment.GetEnvironmentVariable("PHOTOMARKET_MODELS") is { Length: > 0 } custom ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhotoMarket", "models");

    public string PathOf(AiModel model) => Path.Combine(folder, model.FileName);

    public bool IsInstalled(AiModel model) => new FileInfo(PathOf(model)) is { Exists: true } file && file.Length == model.Size;

    /// <summary>Downloads a model and checks its hash: a file with different content is not saved.</summary>
    /// <param name="progress">A fraction from 0 to 1.</param>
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