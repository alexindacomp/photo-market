using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;
using Windows.Devices.Portable;
using Windows.Storage;

namespace PhotoMarket.Core;

public sealed record Phone(string Id, string Name, StorageFolder Root);

/// <summary>Watches phones and cameras that are connected over USB and give out files through MTP or PTP.</summary>
public sealed class PhoneMonitor : IDisposable
{
    private readonly DeviceWatcher _watcher = DeviceInformation.CreateWatcher(StorageDevice.GetDeviceSelector());
    private readonly Dictionary<string, string> _connected = []; // Id and name, including devices that have not opened yet.
    private readonly Dictionary<string, Phone> _phones = [];
    private readonly Lock _lock = new();

    public PhoneMonitor()
    {
        _watcher.Added += (_, device) =>
        {
            lock (_lock)
                _connected[device.Id] = device.Name;
            Refresh();
        };
        _watcher.Updated += (_, _) => Refresh();
        _watcher.Removed += (_, device) =>
        {
            bool removed;
            lock (_lock)
            {
                _connected.Remove(device.Id);
                removed = _phones.Remove(device.Id);
            }
            if (removed)
                Raise();
        };
    }

    /// <summary>Raised on a background thread.</summary>
    public event Action<IReadOnlyList<Phone>>? Changed;

    public void Start() => _watcher.Start();

    /// <summary>Tries to open the devices again: a phone is accessible only after it is unlocked.</summary>
    public void Refresh()
    {
        List<KeyValuePair<string, string>> pending;
        lock (_lock)
            pending = [.. _connected.Where(d => !_phones.ContainsKey(d.Key))];
        var added = false;
        foreach (var (id, name) in pending)
        {
            if (TryOpen(id, name) is not { } phone)
                continue;
            lock (_lock)
                added |= _connected.ContainsKey(id) && _phones.TryAdd(id, phone);
        }
        if (added)
            Raise();
    }

    public void Dispose()
    {
        if (_watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
            _watcher.Stop();
    }

    private static Phone? TryOpen(string id, string name)
    {
        try
        {
            var root = StorageDevice.FromId(id);
            // Flash drives and cards also get into this list, but they have a drive letter and DriveMonitor shows them.
            return root.Path.Length > 0 ? null : new Phone(id, name.Length > 0 ? name : root.DisplayName, root);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private void Raise()
    {
        List<Phone> phones;
        lock (_lock)
            phones = [.. _phones.Values];
        Changed?.Invoke(phones);
    }
}

public static class PhoneScanner
{
    private const int BatchSize = 32;
    private static readonly string[] SkippedFolders = ["Android/data", "Android/obb"];

    /// <summary>Scans the phone's storage. The DCIM camera folder goes first, so that recent pictures appear at once.</summary>
    public static async IAsyncEnumerable<IReadOnlyList<MediaItem>> ScanAsync(
        StorageFolder root, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var folders = new LinkedList<(StorageFolder Folder, string Path)>();
        folders.AddFirst((root, ""));
        while (folders.First is { } next)
        {
            ct.ThrowIfCancellationRequested();
            folders.RemoveFirst();
            var (folder, path) = next.Value;
            var (files, children) = await ListAsync(folder, isRoot: path.Length == 0, ct);

            foreach (var child in children)
            {
                var childPath = path.Length == 0 ? child.Name : $"{path}/{child.Name}";
                if (child.Name.StartsWith('.') || SkippedFolders.Any(s => childPath.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (child.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase))
                    folders.AddFirst((child, childPath));
                else
                    folders.AddLast((child, childPath));
            }

            foreach (var chunk in files.Where(f => MediaTypes.KindOf(f.Name) is not null).Chunk(BatchSize))
            {
                ct.ThrowIfCancellationRequested();
                var items = await Task.WhenAll(chunk.Select(f => DescribeAsync(f, path)));
                yield return [.. items.OfType<MediaItem>()];
            }
        }
    }

    private static async Task<(IReadOnlyList<StorageFile>, IReadOnlyList<StorageFolder>)> ListAsync(
        StorageFolder folder, bool isRoot, CancellationToken ct)
    {
        try
        {
            return (await folder.GetFilesAsync().AsTask(ct), await folder.GetFoldersAsync().AsTask(ct));
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
        {
            if (isRoot)
                throw new IOException("Телефон не отвечает. Разблокируйте его и разрешите доступ к файлам.", ex);
            return ([], []); // A closed system folder does not prevent showing the rest.
        }
    }

    private static async Task<MediaItem?> DescribeAsync(StorageFile file, string folder)
    {
        try
        {
            var properties = await file.GetBasicPropertiesAsync();
            // Some phones do not report the modification date, and Windows then returns the year 1601.
            var date = properties.DateModified.Year > 1980 ? properties.DateModified
                : file.DateCreated.Year > 1980 ? file.DateCreated : DateTimeOffset.Now;
            return new MediaItem($"{folder}/{file.Name}", file.Name, MediaTypes.KindOf(file.Name)!.Value,
                (long)properties.Size, date.UtcDateTime) { PhoneFile = file };
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
