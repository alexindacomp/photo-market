using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using StorageFile = Windows.Storage.StorageFile;

namespace PhotoMarket.Core;

public enum MediaKind { Photo, Video, Audio }

public sealed record MediaItem(string Path, string Name, MediaKind Kind, long Size, DateTime ModifiedUtc)
{
    public string SizeText => FileSize.Format(Size);

    /// <summary>A file on a phone. It has no ordinary path, so <see cref="Path"/> serves only as a name.</summary>
    public StorageFile? PhoneFile { get; init; }

    public async Task<Stream> OpenReadAsync() => PhoneFile is null
        ? new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan)
        : (await PhoneFile.OpenReadAsync()).AsStreamForRead(1024 * 1024);

    // The screen reader reads list items through ToString.
    public override string ToString() => Name;

    /// <summary>Returns null if the file does not exist or is not a media file.</summary>
    public static MediaItem? FromPath(string path)
    {
        var info = new FileInfo(path);
        return info.Exists && MediaTypes.KindOf(path) is { } kind
            ? new MediaItem(info.FullName, info.Name, kind, info.Length, info.LastWriteTimeUtc)
            : null;
    }
}

public static class MediaTypes
{
    private static readonly FrozenDictionary<string, MediaKind> ByExtension = new[]
    {
        (MediaKind.Photo, ".jpg .jpeg .png .heic .heif .webp .gif .bmp .tif .tiff .dng .cr2 .cr3 .nef .arw .raf .orf .rw2"),
        (MediaKind.Video, ".mp4 .mov .m4v .avi .mkv .webm .wmv .mts .m2ts .3gp .mpg .mpeg"),
        (MediaKind.Audio, ".mp3 .m4a .aac .wav .flac .ogg .opus .wma .amr"),
    }
    .SelectMany(g => g.Item2.Split(' '), (g, ext) => KeyValuePair.Create(ext, g.Item1))
    .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static MediaKind? KindOf(string path) =>
        ByExtension.TryGetValue(Path.GetExtension(path), out var kind) ? kind : null;
}

public static class FileSize
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public static string Format(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Б",
        < 1024 * 1024 => $"{bytes / 1024.0:0} КБ",
        < 1024L * 1024 * 1024 => string.Create(Russian, $"{bytes / (1024.0 * 1024):0.0} МБ"),
        _ => string.Create(Russian, $"{bytes / (1024.0 * 1024 * 1024):0.00} ГБ"),
    };
}

public static class MediaScanner
{
    private const int BatchSize = 256;
    private static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>Returns the files found in batches, so that a large disk is shown while it is being scanned.</summary>
    public static async IAsyncEnumerable<IReadOnlyList<MediaItem>> ScanAsync(
        string root, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<IReadOnlyList<MediaItem>>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var producer = Task.Run(() =>
        {
            try
            {
                Produce(root, channel.Writer, stop.Token);
                channel.Writer.Complete();
            }
            catch (Exception ex)
            {
                channel.Writer.Complete(ex);
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var batch in channel.Reader.ReadAllAsync(ct))
                yield return batch;
        }
        finally
        {
            stop.Cancel();
            await producer;
        }
    }

    public static IEnumerable<MediaItem> Enumerate(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        return new DirectoryInfo(root).EnumerateFiles("*", options)
            .Select(f => MediaTypes.KindOf(f.Name) is { } kind
                ? new MediaItem(f.FullName, f.Name, kind, f.Length, f.LastWriteTimeUtc)
                : null)
            .OfType<MediaItem>();
    }

    private static void Produce(string root, ChannelWriter<IReadOnlyList<MediaItem>> writer, CancellationToken ct)
    {
        var batch = new List<MediaItem>(BatchSize);
        var clock = Stopwatch.StartNew();
        foreach (var item in Enumerate(root))
        {
            ct.ThrowIfCancellationRequested();
            batch.Add(item);
            if (batch.Count < BatchSize && clock.Elapsed < BatchInterval)
                continue;
            writer.TryWrite(batch);
            batch = new List<MediaItem>(BatchSize);
            clock.Restart();
        }
        if (batch.Count > 0)
            writer.TryWrite(batch);
    }
}
