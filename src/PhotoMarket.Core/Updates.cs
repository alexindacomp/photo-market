using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhotoMarket.Core;

public static class AppVersion
{
    /// <summary>Версия программы. Задаётся один раз, в Directory.Build.props.</summary>
    public static Version Current { get; } = typeof(AppVersion).Assembly.GetName().Version!;

    public static string Text => Current.ToString(3);
}

/// <param name="Notes">Что нового, обычным текстом.</param>
public sealed record AppUpdate(Version Version, string Notes, Uri Download, long Size, string Sha256);

/// <summary>GitHub не показал релизы: нет токена, он истёк или не даёт доступа к репозиторию.</summary>
public sealed class UpdateAccessException(string message, bool hasToken) : Exception(message)
{
    public bool HasToken => hasToken;
}

/// <summary>
/// Находит новую версию в релизах GitHub и ставит её поверх текущей. Репозиторий закрытый, поэтому нужен токен
/// с правом чтения. Если репозиторий откроют, всё заработает и без токена.
/// </summary>
/// <param name="folder">Папка программы.</param>
/// <param name="source">Другой адрес последнего релиза, для проверки обновлений без GitHub. Токен туда не отправляется.</param>
public sealed class Updater(string folder, ISecrets secrets, Version current, HttpMessageHandler? handler = null, Uri? source = null)
{
    public const string AssetName = "PhotoMarket-win-x64.zip";
    public const string ProgramName = "PhotoMarket.exe";

    private static readonly Uri LatestRelease = new("https://api.github.com/repos/alexindacomp/photo-market/releases/latest");

    public static Uri? CustomSource =>
        Uri.TryCreate(Environment.GetEnvironmentVariable("PHOTOMARKET_UPDATES"), UriKind.Absolute, out var url) ? url : null;

    // Внутри папки программы, чтобы файлы перемещались в пределах одного диска: это мгновенно.
    private readonly string _work = Path.Combine(folder, ".update");

    private readonly Lock _gate = new();
    private bool _installing;

    private string NewFiles => Path.Combine(_work, "new");
    private string OldFiles => Path.Combine(_work, "old");
    private string Marker => Path.Combine(_work, "installed");

    /// <returns>null, если установлена последняя версия.</returns>
    /// <exception cref="UpdateAccessException">Нужен другой токен.</exception>
    /// <exception cref="ServiceException">GitHub недоступен или ответил непонятно.</exception>
    public async Task<AppUpdate?> CheckAsync(CancellationToken ct = default)
    {
        using var http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            using var request = Request(source ?? LatestRelease, "application/vnd.github+json");
            using var response = await http.SendAsync(request, ct);
            var hasToken = request.Headers.Authorization is not null;
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    throw new UpdateAccessException("Токен GitHub не подошёл или истёк. Создайте новый.", hasToken);
                case HttpStatusCode.NotFound:
                    // GitHub намеренно не отличает закрытый репозиторий от несуществующего.
                    throw new UpdateAccessException(hasToken
                        ? "Токен GitHub не даёт доступа к релизам программы. Проверьте, что в нём выбран репозиторий photo-market и право Contents."
                        : "Чтобы получать обновления, добавьте токен GitHub.", hasToken);
            }
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new ServiceException($"GitHub не ответил на проверку обновлений (код {(int)response.StatusCode}). Попробуйте позже.");
            return Parse(body);
        }
        catch (HttpRequestException ex)
        {
            throw new ServiceException($"Нет связи с GitHub. {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("GitHub слишком долго не отвечает. Попробуйте позже.", ex);
        }
    }

    /// <summary>
    /// Скачивает версию, проверяет её и ставит на место текущей. Если что-то пошло не так, возвращает прежние файлы.
    /// Запущенную программу Windows не даёт перезаписать, но даёт переместить, поэтому отдельный установщик не нужен.
    /// После этого программу надо сразу перезапустить.
    /// </summary>
    /// <param name="progress">Доля от 0 до 1.</param>
    public async Task InstallAsync(AppUpdate update, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _installing = true;
            CleanWorkFolder();
        }
        try
        {
            var zip = Path.Combine(_work, AssetName);
            using (var request = Request(update.Download, "application/octet-stream"))
                await VerifiedDownload.SaveAsync(handler, request, zip, update.Size, update.Sha256, progress, ct);
            await Task.Run(() =>
            {
                ZipFile.ExtractToDirectory(zip, NewFiles);
                File.Delete(zip);
                if (!File.Exists(Path.Combine(NewFiles, ProgramName)))
                    throw new ServiceException("В обновлении нет программы. Сообщите разработчику.");
                ct.ThrowIfCancellationRequested();
                Swap();
            }, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ServiceException($"Не удалось скачать обновление. {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidDataException)
        {
            throw new ServiceException($"Не удалось скачать обновление. {ex.Message}", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ServiceException($"Не удалось заменить файлы в папке {folder}. Осталась прежняя версия. {ex.Message}", ex);
        }
        finally
        {
            lock (_gate)
                _installing = false;
        }
    }

    /// <summary>Убирает прежнюю версию после обновления. Файлы, которые ещё заняты, удалятся при следующем запуске.</summary>
    /// <returns>true, если программу только что обновили.</returns>
    public bool CleanUp()
    {
        lock (_gate)
            return !_installing && CleanWorkFolder(); // Иначе уборка при запуске удалит обновление, которое уже ставится.
    }

    private bool CleanWorkFolder()
    {
        if (!Directory.Exists(_work))
            return false;
        var updated = File.Exists(Marker);
        foreach (var file in Directory.GetFiles(_work, "*", SearchOption.AllDirectories))
            Try(() => File.Delete(file));
        foreach (var directory in Directory.GetDirectories(_work, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            Try(() => Directory.Delete(directory));
        Try(() => Directory.Delete(_work));
        return updated;
    }
    /// <summary>Меняет файлы местами. Чужие файлы в папке, например ffmpeg.exe, не трогает.</summary>
    private void Swap()
    {
        var moves = new Stack<(string From, string To)>();
        try
        {
            // Прежние файлы от прошлого раза могли остаться занятыми, поэтому папка каждый раз новая.
            var old = Path.Combine(OldFiles, Guid.NewGuid().ToString("N"));
            foreach (var file in Directory.GetFiles(NewFiles, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetRelativePath(NewFiles, file);
                var target = Path.Combine(folder, name);
                if (File.Exists(target))
                    Move(target, Path.Combine(old, name));
                Move(file, target);
            }
            File.WriteAllText(Marker, "");
        }
        catch
        {
            while (moves.TryPop(out var move))
                Try(() => File.Move(move.To, move.From));
            throw;
        }

        void Move(string from, string to)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to);
            moves.Push((from, to));
        }
    }

    private static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private AppUpdate? Parse(string body)
    {
        try
        {
            var release = JsonNode.Parse(body)!;
            var version = Version.Parse(((string)release["tag_name"]!).TrimStart('v'));
            if (version <= new Version(current.Major, current.Minor, current.Build))
                return null;
            var asset = release["assets"]!.AsArray().FirstOrDefault(a => (string?)a!["name"] == AssetName)
                ?? throw new ServiceException($"В версии {version} нет файла {AssetName}.");
            if ((string?)asset["digest"] is not { } digest || !digest.StartsWith("sha256:", StringComparison.Ordinal))
                throw new ServiceException($"GitHub не сообщил контрольную сумму версии {version}, поэтому ставить её небезопасно.");
            return new AppUpdate(version, ((string?)release["body"] ?? "").Trim(),
                new Uri((string)asset["url"]!), (long)asset["size"]!, digest["sha256:".Length..]);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidOperationException or NullReferenceException)
        {
            throw new ServiceException("GitHub прислал непонятный ответ. Попробуйте позже.", ex);
        }
    }

    /// <summary>Сам файл GitHub отдаёт с другого адреса. При переходе туда HttpClient токен не передаёт.</summary>
    private HttpRequestMessage Request(Uri url, string accept)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("PhotoMarket", current.ToString(3)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (source is null && secrets[Secret.GitHubToken] is { } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }
}
