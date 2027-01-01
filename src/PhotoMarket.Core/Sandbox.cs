using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PhotoMarket.Core;

public enum ImportStatus { Imported, Duplicate, Failed }

public enum ResultKind { Compressed, Edited, BackgroundRemoved, Upscaled, Denoised, Described }

/// <param name="Path">A file in the sandbox: a new one or a duplicate that was already there.</param>
public sealed record ImportResult(string Source, ImportStatus Status, string? Path = null, string? Error = null);

public readonly record struct OperationProgress(int Done, int Total, string CurrentName, double Fraction);

/// <summary>The shared folder for files from all devices. The files themselves are the source of truth, there is no separate index.</summary>
public sealed class Sandbox
{
    private const string TempFolder = ".tmp";
    private const int BufferSize = 1024 * 1024;
    private static readonly TimeSpan LeftoverAge = TimeSpan.FromDays(1);

    private readonly SemaphoreSlim _importLock = new(1, 1);
    private readonly Lock _nameLock = new();
    private readonly string _temp;

    public Sandbox(string root)
    {
        Root = Path.GetFullPath(root);
        _temp = Path.Combine(Root, TempFolder);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(_temp).Attributes |= FileAttributes.Hidden;
        // The MCP server may be working with the same folder, so recent temporary files are left alone.
        foreach (var leftover in Directory.EnumerateFiles(_temp).Where(f => DateTime.UtcNow - File.GetCreationTimeUtc(f) > LeftoverAge))
            TryDelete(leftover);
    }

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PhotoMarket");

    public string Root { get; }

    public bool Contains(string path) =>
        Path.GetFullPath(path).StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public Task<IReadOnlyList<ImportResult>> ImportAsync(
        IReadOnlyList<string> paths, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
        ImportAsync([.. paths.Select(p => (p, (MediaItem?)null))], progress, ct);

    public Task<IReadOnlyList<ImportResult>> ImportAsync(
        IReadOnlyList<MediaItem> items, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
        ImportAsync([.. items.Select(i => (i.Path, i.PhoneFile is null ? null : i))], progress, ct);

    /// <summary>Adds a file already received at a temporary path. The caller removes the temporary file.</summary>
    public async Task<ImportResult> AddReceivedAsync(
        string tempPath, string name, DateTime modifiedUtc, CancellationToken ct = default)
    {
        await _importLock.WaitAsync(ct);
        try
        {
            var size = new FileInfo(tempPath).Length;
            var sameSize = await Task.Run(() => IndexBySize().GetValueOrDefault(size), ct);
            return await FindDuplicateAsync(() => Task.FromResult<Stream>(OpenRead(tempPath)), sameSize, ct) is { } duplicate
                ? new ImportResult(name, ImportStatus.Duplicate, duplicate)
                : new ImportResult(name, ImportStatus.Imported, CommitImport(tempPath, name, modifiedUtc));
        }
        finally
        {
            _importLock.Release();
        }
    }

    public string NewTempPath() => Path.Combine(_temp, Guid.NewGuid().ToString("N"));

    /// <summary>Moves a finished processing result into the sandbox under a free name.</summary>
    public string CommitResult(string tempPath, ResultKind kind, string sourceName, string extension, DateTime modifiedUtc)
    {
        var (folder, suffix) = kind switch
        {
            ResultKind.Compressed => ("Сжатое", "сжато"),
            ResultKind.BackgroundRemoved => ("Изменённое", "без фона"),
            ResultKind.Upscaled => ("Изменённое", "увеличено"),
            ResultKind.Denoised => ("Изменённое", "без шума"),
            ResultKind.Described => ("Изменённое", "по описанию"),
            _ => ("Изменённое", "правка"),
        };
        File.SetLastWriteTimeUtc(tempPath, modifiedUtc);
        var name = $"{Path.GetFileNameWithoutExtension(sourceName)} ({suffix}){extension}";
        return MoveToFreeName(tempPath, Path.Combine(Root, folder), name);
    }
    /// <summary>
    /// Deletes a temporary file. After FFmpeg is stopped, Windows holds the file for a few dozen milliseconds more,
    /// so there are retries. If they fail too, the next start of the program will remove the file.
    /// </summary>
    public static async Task DeleteTempAsync(string path)
    {
        for (var attempt = 0; attempt < 20 && !TryDelete(path); attempt++)
            await Task.Delay(50);
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<IReadOnlyList<ImportResult>> ImportAsync(
        IReadOnlyList<(string Source, MediaItem? PhoneItem)> sources, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        await _importLock.WaitAsync(ct);
        try
        {
            return await Task.Run(() => ImportCoreAsync(sources, progress, ct), ct);
        }
        finally
        {
            _importLock.Release();
        }
    }

    private async Task<IReadOnlyList<ImportResult>> ImportCoreAsync(
        IReadOnlyList<(string Source, MediaItem? PhoneItem)> sources, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var bySize = IndexBySize();
        var results = new List<ImportResult>(sources.Count);

        for (var i = 0; i < sources.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (source, phoneItem) = sources[i];
            progress?.Report(new OperationProgress(i, sources.Count, Path.GetFileName(source), (double)i / sources.Count));
            try
            {
                results.Add(await ImportOneAsync(source, phoneItem, bySize, ct));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
            {
                results.Add(new ImportResult(source, ImportStatus.Failed, Error: ex.Message));
            }
        }
        return results;
    }

    private async Task<ImportResult> ImportOneAsync(
        string source, MediaItem? phoneItem, Dictionary<long, List<string>> bySize, CancellationToken ct)
    {
        if (phoneItem is null && Contains(source))
            return new ImportResult(source, ImportStatus.Duplicate, source);

        var item = phoneItem ?? MediaItem.FromPath(source) ?? throw new FileNotFoundException("Файл не найден.");
        var candidates = bySize.GetValueOrDefault(item.Size);
        if (await FindDuplicateAsync(item.OpenReadAsync, candidates, ct) is { } duplicate)
            return new ImportResult(source, ImportStatus.Duplicate, duplicate);

        var temp = NewTempPath();
        try
        {
            await using (var input = await item.OpenReadAsync())
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
                await input.CopyToAsync(output, BufferSize, ct);

            if (new FileInfo(temp).Length != item.Size)
                throw new IOException("Файл скопирован не полностью.");

            var target = CommitImport(temp, item.Name, item.ModifiedUtc);
            if (candidates is null)
                bySize[item.Size] = candidates = [];
            candidates.Add(target);
            return new ImportResult(source, ImportStatus.Imported, target);
        }
        finally
        {
            await DeleteTempAsync(temp);
        }
    }

    // A duplicate is possible only among files of the same size, so the hash is calculated only for them.
    private Dictionary<long, List<string>> IndexBySize() =>
        MediaScanner.Enumerate(Root).GroupBy(i => i.Size, i => i.Path).ToDictionary(g => g.Key, g => g.ToList());

    private static async Task<string?> FindDuplicateAsync(
        Func<Task<Stream>> open, List<string>? sameSize, CancellationToken ct)
    {
        if (sameSize is null)
            return null;
        byte[] hash;
        await using (var stream = await open())
            hash = await SHA256.HashDataAsync(stream, ct);
        foreach (var candidate in sameSize.Where(File.Exists))
        {
            await using var stream = OpenRead(candidate);
            if ((await SHA256.HashDataAsync(stream, ct)).AsSpan().SequenceEqual(hash))
                return candidate;
        }
        return null;
    }

    private string CommitImport(string temp, string name, DateTime modifiedUtc)
    {
        File.SetLastWriteTimeUtc(temp, modifiedUtc);
        return MoveToFreeName(temp, Path.Combine(Root, modifiedUtc.ToLocalTime().ToString("yyyy-MM")), name);
    }
    private string MoveToFreeName(string temp, string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        lock (_nameLock)
        {
            var target = Path.Combine(folder, name);
            for (var n = 2; ; n++)
            {
                try
                {
                    File.Move(temp, target);
                    return target;
                }
                catch (IOException) when (Path.Exists(target))
                {
                    // The name is taken, perhaps just now by another process.
                    target = Path.Combine(folder, $"{stem} ({n}){extension}");
                }
            }
        }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
}
