using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PhotoMarket.Core;

public enum ImportStatus { Imported, Duplicate, Failed }

public enum ResultKind { Compressed, Edited, BackgroundRemoved, Upscaled, Denoised, Described }

/// <param name="Path">A file in the sandbox: a new one or a duplicate that was already there.</param>
public sealed record ImportResult(string Source, ImportStatus Status, string? Path = null, string? Error = null);

/// <param name="Folder">Where to put the file inside the sandbox. null means the folder of its month.</param>
public sealed record ImportSource(string Path, string? Folder = null, MediaItem? PhoneItem = null)
{
    /// <summary>Finds media in a folder with its subfolders and keeps their names. A file is returned as it is, other types are skipped.</summary>
    public static IEnumerable<ImportSource> Expand(string path)
    {
        if (!Directory.Exists(path))
            return MediaTypes.KindOf(path) is null ? [] : [new ImportSource(path)];
        var root = new DirectoryInfo(path);
        var name = root.Parent is null || root.Name.StartsWith('.') ? null : root.Name; // A whole drive has no name of its own.
        return MediaScanner.Enumerate(root.FullName).Select(item => new ImportSource(item.Path, name is null ? null
            : System.IO.Path.Combine(name, System.IO.Path.GetDirectoryName(System.IO.Path.GetRelativePath(root.FullName, item.Path)) ?? "")));
    }
}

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
        ImportAsync([.. paths.Select(p => new ImportSource(p))], progress, ct);

    public Task<IReadOnlyList<ImportResult>> ImportAsync(
        IReadOnlyList<MediaItem> items, IProgress<OperationProgress>? progress = null, CancellationToken ct = default) =>
        ImportAsync([.. items.Select(i => new ImportSource(i.Path, PhoneItem: i.PhoneFile is null ? null : i))], progress, ct);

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

    /// <summary>Folders the user can open separately: added ones and the results of processing. Folders of months are left out.</summary>
    public IReadOnlyList<string> GetFolders()
    {
        try
        {
            return [.. new DirectoryInfo(Root).EnumerateDirectories()
                .Where(d => !d.Attributes.HasFlag(FileAttributes.Hidden) && !IsMonth(d.Name) && MediaScanner.Enumerate(d.FullName).Any())
                .Select(d => d.Name).Order(StringComparer.CurrentCultureIgnoreCase)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        static bool IsMonth(string name) => DateTime.TryParseExact(name, "yyyy-MM", null, System.Globalization.DateTimeStyles.None, out _);
    }

    /// <summary>Free space on the disk with the sandbox, or null if it is unknown, for example for a network folder.</summary>
    public long? GetFreeSpace()
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Root)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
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

    public async Task<IReadOnlyList<ImportResult>> ImportAsync(
        IReadOnlyList<ImportSource> sources, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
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
        IReadOnlyList<ImportSource> sources, IProgress<OperationProgress>? progress, CancellationToken ct)
    {
        var bySize = IndexBySize();
        var results = new List<ImportResult>(sources.Count);

        for (var i = 0; i < sources.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var source = sources[i];
            progress?.Report(new OperationProgress(i, sources.Count, Path.GetFileName(source.Path), (double)i / sources.Count));
            try
            {
                results.Add(await ImportOneAsync(source, bySize, ct));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
            {
                results.Add(new ImportResult(source.Path, ImportStatus.Failed, Error: ex.Message));
            }
        }
        return results;
    }

    private async Task<ImportResult> ImportOneAsync(
        ImportSource import, Dictionary<long, List<string>> bySize, CancellationToken ct)
    {
        var (source, folder, phoneItem) = import;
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

            var target = CommitImport(temp, item.Name, item.ModifiedUtc, folder);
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

    private string CommitImport(string temp, string name, DateTime modifiedUtc, string? folder = null)
    {
        File.SetLastWriteTimeUtc(temp, modifiedUtc);
        return MoveToFreeName(temp, Path.Combine(Root, folder ?? modifiedUtc.ToLocalTime().ToString("yyyy-MM")), name);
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
