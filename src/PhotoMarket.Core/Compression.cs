namespace PhotoMarket.Core;

public enum CompressionLevel { Quality, Balanced, Smallest }

/// <param name="PhotoQuality">JPEG quality, 1–100.</param>
/// <param name="PhotoMaxSide">Limit for the long side in pixels, null keeps the size.</param>
/// <param name="AvLevel">Compression level for video and audio.</param>
public sealed record CompressionOptions(
    int PhotoQuality = 80, int? PhotoMaxSide = 2560, CompressionLevel AvLevel = CompressionLevel.Balanced);

public enum CompressionStatus { Compressed, NotSmaller, Failed }

public sealed record CompressionResult(
    MediaItem Source, CompressionStatus Status, string? Path = null, long ResultSize = 0, string? Error = null);

/// <summary>An expected processing error whose text can be shown to the user.</summary>
public sealed class MediaProcessingException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class MediaCompressor(Sandbox sandbox, Ffmpeg ffmpeg)
{
    public async Task<IReadOnlyList<CompressionResult>> CompressAsync(
        IReadOnlyList<MediaItem> items, CompressionOptions options,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        var results = new List<CompressionResult>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[i];
            var index = i;
            void Report(double fraction) => progress?.Report(
                new OperationProgress(index, items.Count, item.Name, (index + fraction) / items.Count));

            Report(0);
            results.Add(await Task.Run(() => CompressOneAsync(item, options, Report, ct), ct));
        }
        return results;
    }

    private async Task<CompressionResult> CompressOneAsync(
        MediaItem item, CompressionOptions options, Action<double> report, CancellationToken ct)
    {
        var temp = sandbox.NewTempPath();
        try
        {
            var extension = item.Kind switch
            {
                MediaKind.Photo => await PhotoCodec.EncodeAsync(
                    await PhotoCodec.DecodeAsync(item.Path, options.PhotoMaxSide, ct), item.Path, temp, options.PhotoQuality, ct),
                MediaKind.Video => await ffmpeg.EncodeVideoAsync(item.Path, temp, options.AvLevel, report, ct),
                _ => await ffmpeg.EncodeAudioAsync(item.Path, temp, options.AvLevel, report, ct),
            };
            var size = new FileInfo(temp).Length;
            if (size >= new FileInfo(item.Path).Length)
                return new CompressionResult(item, CompressionStatus.NotSmaller, ResultSize: size);

            var path = sandbox.CommitResult(temp, ResultKind.Compressed, item.Name, extension, item.ModifiedUtc);
            return new CompressionResult(item, CompressionStatus.Compressed, path, size);
        }
        catch (Exception ex) when (ex is MediaProcessingException or IOException or UnauthorizedAccessException)
        {
            return new CompressionResult(item, CompressionStatus.Failed, Error: ex.Message);
        }
        finally
        {
            await Sandbox.DeleteTempAsync(temp);
        }
    }
}
