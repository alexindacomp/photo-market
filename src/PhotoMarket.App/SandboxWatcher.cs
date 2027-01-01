using Microsoft.UI.Dispatching;
using PhotoMarket.Core;

namespace PhotoMarket.App;

/// <summary>Замечает файлы, которые добавили в сендбокс не из окна программы: Claude, ChatGPT или проводник.</summary>
public sealed class SandboxWatcher : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IReadOnlyList<MediaItem>, bool> _added;
    private readonly string _serviceFolder;

    /// <param name="added">Показывает новые файлы. Возвращает false, если сейчас не может и надо повторить позже.</param>
    public SandboxWatcher(string root, DispatcherQueue dispatcher, Func<IReadOnlyList<MediaItem>, bool> added)
    {
        _added = added;
        _serviceFolder = Path.Combine(root, ".tmp") + Path.DirectorySeparatorChar;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.IsRepeating = false;
        _timer.Tick += (_, _) => Flush();
        _watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName };
        _watcher.Created += (_, e) => dispatcher.TryEnqueue(() => Add(e.FullPath));
        _watcher.Renamed += (_, e) => dispatcher.TryEnqueue(() => Add(e.FullPath));
        _watcher.EnableRaisingEvents = true;
    }

    public void Dispose()
    {
        _watcher.Dispose();
        _timer.Stop();
    }

    private void Add(string path)
    {
        if (MediaTypes.KindOf(path) is null || path.StartsWith(_serviceFolder, StringComparison.OrdinalIgnoreCase))
            return;
        _pending.Add(path);
        _timer.Start();
    }

    private void Flush()
    {
        _pending.RemoveWhere(p => !File.Exists(p));
        var ready = _pending.Where(IsComplete).ToList();
        var items = ready.Select(MediaItem.FromPath).OfType<MediaItem>().ToList();
        if (items.Count == 0 || _added(items))
            _pending.ExceptWith(ready);
        if (_pending.Count > 0)
            _timer.Start();
    }

    /// <summary>Проводник держит файл открытым, пока копирует.</summary>
    private static bool IsComplete(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
