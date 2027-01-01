using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhotoMarket.Core;

/// <summary>
/// Copies files from Google Drive and Google Photos to the sandbox. The user picks them in Google's own windows,
/// so the program sees only the picked files and never the whole Drive or library.
/// </summary>
public sealed class GoogleFiles : IDisposable
{
    private const string DriveScope = "https://www.googleapis.com/auth/drive.file";
    private const string PhotosScope = "https://www.googleapis.com/auth/photospicker.mediaitems.readonly";
    private const string PhotosApi = "https://photospicker.googleapis.com/v1";
    private const int BufferSize = 1024 * 1024;

    // Google's picker shows only these types. Without the list it would also offer documents and tables.
    private const string PickedTypes =
        "image/jpeg,image/png,image/heic,image/heif,image/webp,image/gif,image/bmp,image/tiff,image/x-adobe-dng,"
        + "video/mp4,video/quicktime,video/x-msvideo,video/x-matroska,video/webm,video/x-ms-wmv,video/3gpp,video/mpeg,"
        + "audio/mpeg,audio/mp4,audio/x-m4a,audio/aac,audio/wav,audio/x-wav,audio/flac,audio/x-flac,audio/ogg";

    private static readonly TimeSpan PickTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly ISecrets _secrets;
    private readonly Sandbox _sandbox;
    private readonly HttpClient _http;
    private readonly GoogleSignIn _google;

    public GoogleFiles(ISecrets secrets, Sandbox sandbox, HttpMessageHandler? handler = null)
    {
        _secrets = secrets;
        _sandbox = sandbox;
        // A redirect is not followed automatically: it could take the access token to another site.
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        _google = new GoogleSignIn(_http);
    }

    /// <summary>Opens the Google Drive picker and copies the picked files. The access is not saved.</summary>
    public async Task<IReadOnlyList<ImportResult>> AddFromDriveAsync(
        GoogleClient client, Action<Uri> openBrowser, IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        GoogleGrant grant;
        try
        {
            grant = await _google.AuthorizeAsync(client, DriveScope, openBrowser, PickTimeout, ct,
                ("prompt", "consent"), ("trigger_onepick", "true"), ("allow_multiple", "true"), ("mimetypes", PickedTypes));
        }
        catch (ExpiredGrantException ex)
        {
            throw new ServiceException("Google Диск не подтвердил выбор. Попробуйте ещё раз.", ex);
        }
        var ids = grant.Answer.GetValueOrDefault("picked_file_ids", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ids.Length == 0)
            throw new ServiceException("На Google Диске ничего не выбрано.");

        var token = grant.AccessToken;
        return await CopyAsync(ids, progress, async (id, report) =>
        {
            var address = $"https://www.googleapis.com/drive/v3/files/{Uri.EscapeDataString(id)}?supportsAllDrives=true";
            var file = await GetJsonAsync(HttpMethod.Get, address + "&fields=name,mimeType,size,modifiedTime", token, ct);
            var name = (string?)file["name"] ?? id;
            return await SaveAsync(address + "&alt=media", token, name, (string?)file["mimeType"], ParseTime(file["modifiedTime"]),
                fraction => report(name, fraction), ct);
        }, ct);
    }

    /// <summary>Opens the Google Photos picker, waits until the user is done and copies the picked photos and videos.</summary>
    /// <param name="waiting">Called when the picker is open and the program starts waiting.</param>
    public async Task<IReadOnlyList<ImportResult>> AddFromPhotosAsync(
        GoogleClient client, Action<Uri> openBrowser, IProgress<OperationProgress>? progress = null, Action? waiting = null, CancellationToken ct = default)
    {
        var token = await GetPhotosTokenAsync(client, openBrowser, ct);
        var session = await GetJsonAsync(HttpMethod.Post, PhotosApi + "/sessions", token, ct);
        var id = (string?)session["id"] ?? throw Unclear();
        try
        {
            if (!Uri.TryCreate((string?)session["pickerUri"] + "/autoclose", UriKind.Absolute, out var picker)
                || picker.Scheme != Uri.UriSchemeHttps || !IsGoogle(picker.Host))
                throw Unclear();
            openBrowser(picker);
            waiting?.Invoke();
            await WaitForPickAsync(session, id, token, ct);

            var items = new List<JsonNode>();
            string? page = null;
            do
            {
                var list = await GetJsonAsync(HttpMethod.Get,
                    $"{PhotosApi}/mediaItems?sessionId={Uri.EscapeDataString(id)}&pageSize=100"
                    + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page)), token, ct);
                items.AddRange(list["mediaItems"]?.AsArray().OfType<JsonNode>() ?? []);
                page = (string?)list["nextPageToken"];
            }
            while (!string.IsNullOrEmpty(page));
            if (items.Count == 0)
                throw new ServiceException("В Google Фото ничего не выбрано.");

            return await CopyAsync(items, progress, async (item, report) =>
            {
                var file = item["mediaFile"];
                var video = (string?)item["type"] == "VIDEO";
                var name = (string?)file?["filename"] ?? (string?)item["id"] ?? "photo";
                if (video) // Google gives out videos re-encoded to MP4.
                    name = Path.ChangeExtension(name, ".mp4");
                return await SaveAsync((string?)file?["baseUrl"] + (video ? "=dv" : "=d"), token, name, (string?)file?["mimeType"],
                    ParseTime(item["createTime"]), fraction => report(name, fraction), ct);
            }, ct);
        }
        finally
        {
            await DeleteSessionAsync(id, token);
        }
    }

    /// <summary>The sign-in to Google Photos is saved, so that it is not asked for every time.</summary>
    public bool IsPhotosConnected => _secrets[Secret.GooglePhotosToken] is not null;

    /// <summary>Forgets the sign-in on this computer and revokes access at Google.</summary>
    /// <returns>false if Google did not confirm it and access has to be revoked manually in the account.</returns>
    public async Task<bool> DisconnectPhotosAsync(CancellationToken ct = default)
    {
        var token = _secrets[Secret.GooglePhotosToken];
        _secrets[Secret.GooglePhotosToken] = null;
        return token is null || await _google.RevokeAsync(token, ct);
    }

    public void Dispose() => _http.Dispose();

    private async Task<string> GetPhotosTokenAsync(GoogleClient client, Action<Uri> openBrowser, CancellationToken ct)
    {
        if (_secrets[Secret.GooglePhotosToken] is { } saved)
        {
            if (await _google.RefreshAsync(client, saved, ct) is { } token)
                return GoogleSignIn.AccessToken(token);
            _secrets[Secret.GooglePhotosToken] = null;
        }
        GoogleGrant grant;
        try
        {
            grant = await _google.AuthorizeAsync(client, PhotosScope, openBrowser, TimeSpan.FromMinutes(5), ct);
        }
        catch (ExpiredGrantException ex)
        {
            throw new ServiceException("Вход в Google не удался. Попробуйте ещё раз.", ex);
        }
        if (!grant.Allows(PhotosScope))
            throw new ServiceException("Google не дал доступ к выбору фото. Войдите ещё раз и отметьте этот пункт.");
        _secrets[Secret.GooglePhotosToken] = (string?)grant.Token["refresh_token"];
        return grant.AccessToken;
    }

    private async Task WaitForPickAsync(JsonObject session, string id, string token, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + PickTimeout;
        while ((bool?)session["mediaItemsSet"] != true)
        {
            if (DateTime.UtcNow > deadline)
                throw new ServiceException("Выбор в Google Фото не завершён за 20 минут. Попробуйте ещё раз.");
            await Task.Delay(ParseInterval((string?)session["pollingConfig"]?["pollInterval"]), ct);
            session = await GetJsonAsync(HttpMethod.Get, $"{PhotosApi}/sessions/{Uri.EscapeDataString(id)}", token, ct);
        }
    }

    private async Task DeleteSessionAsync(string id, string token)
    {
        try
        {
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await GetJsonAsync(HttpMethod.Delete, $"{PhotosApi}/sessions/{Uri.EscapeDataString(id)}", token, patience.Token);
        }
        catch (Exception ex) when (ex is ServiceException or OperationCanceledException)
        {
            // The session expires by itself, this is only tidying up.
        }
    }

    private static async Task<IReadOnlyList<ImportResult>> CopyAsync<T>(
        IReadOnlyList<T> sources, IProgress<OperationProgress>? progress,
        Func<T, Action<string, double>, Task<ImportResult>> copy, CancellationToken ct)
    {
        var results = new List<ImportResult>(sources.Count);
        foreach (var source in sources)
        {
            var (done, current) = (results.Count, "");
            try
            {
                results.Add(await copy(source, (name, fraction) =>
                {
                    current = name;
                    progress?.Report(new OperationProgress(done, sources.Count, name, (done + fraction) / sources.Count));
                }));
            }
            catch (Exception ex) when (ex is ServiceException or IOException or UnauthorizedAccessException && !ct.IsCancellationRequested)
            {
                results.Add(new ImportResult(current.Length > 0 ? current : "Файл Google", ImportStatus.Failed, Error: ex.Message));
            }
        }
        return results;
    }

    private async Task<ImportResult> SaveAsync(
        string address, string token, string name, string? type, DateTime modifiedUtc, Action<double> report, CancellationToken ct)
    {
        report(0);
        using var response = await SendAsync(HttpMethod.Get, address, token, ct);
        name = FixName(PhoneTransferServer.SafeFileName(name), response.Content.Headers.ContentType?.MediaType ?? type);
        if (MediaTypes.KindOf(name) is null)
            throw new ServiceException("Это не фото, видео или аудио.");

        var temp = _sandbox.NewTempPath();
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
                await CopyAsync(input, output, response.Content.Headers.ContentLength, report, ct);
            return await _sandbox.AddReceivedAsync(temp, name, modifiedUtc, ct);
        }
        finally
        {
            await Sandbox.DeleteTempAsync(temp);
        }
    }

    private static async Task CopyAsync(Stream input, Stream output, long? length, Action<double> report, CancellationToken ct)
    {
        var buffer = new byte[BufferSize];
        long total = 0;
        try
        {
            while (true)
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stall.CancelAfter(StallTimeout);
                var read = await input.ReadAsync(buffer, stall.Token);
                if (read == 0)
                    break;
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                total += read;
                if (length > 0)
                    report((double)total / length.Value);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new ServiceException("Связь с Google оборвалась.", ex);
        }
        if (length is { } expected && total != expected)
            throw new ServiceException("Файл скачан не полностью.");
    }

    private async Task<JsonObject> GetJsonAsync(HttpMethod method, string address, string token, CancellationToken ct)
    {
        using var response = await SendAsync(method, address, token, ct);
        try
        {
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject ?? [];
        }
        catch (JsonException) when (method == HttpMethod.Delete)
        {
            return [];
        }
        catch (JsonException ex)
        {
            throw Unclear(ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ServiceException($"Нет связи с Google. {ex.Message}", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string address, string token, CancellationToken ct)
    {
        // The address of a photo comes from Google's answer, and the token must not go anywhere else.
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !IsGoogle(uri.Host))
            throw Unclear();
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method == HttpMethod.Post)
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(StallTimeout);
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, patience.Token);
        }
        catch (HttpRequestException ex)
        {
            throw new ServiceException($"Нет связи с Google. {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("Google слишком долго не отвечает. Попробуйте позже.", ex);
        }
        if (response.IsSuccessStatusCode)
            return response;
        using (response)
        {
            var details = ApiError.Read(await response.Content.ReadAsStringAsync(ct));
            throw new ServiceException(response.StatusCode == HttpStatusCode.Forbidden
                ? $"Google не дал доступ. Проверьте, что в Google Cloud включены нужные API: ссылки на них есть в разделе «Настройки → Google». {details}".Trim()
                : $"Google вернул ошибку. {details}".Trim());
        }
    }

    internal static bool IsGoogle(string host) =>
        host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".googleusercontent.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Google may convert a file, for example HEIC to JPEG, and keep the old name.</summary>
    private static string FixName(string name, string? type)
    {
        var extension = type switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/heic" => ".heic",
            "image/webp" => ".webp",
            "video/mp4" => ".mp4",
            "video/quicktime" => ".mov",
            "audio/mpeg" => ".mp3",
            _ => null,
        };
        var converted = type == "image/jpeg" && Path.GetExtension(name).ToLowerInvariant() is not (".jpg" or ".jpeg");
        return extension is not null && (converted || MediaTypes.KindOf(name) is null) ? Path.ChangeExtension(name, extension) : name;
    }

    private static DateTime ParseTime(JsonNode? value) =>
        DateTime.TryParse((string?)value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time)
            && time.Year > 1980 ? time : DateTime.UtcNow;

    private static TimeSpan ParseInterval(string? value) =>
        double.TryParse(value?.TrimEnd('s'), CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(Math.Clamp(seconds, 0.05, 30)) : TimeSpan.FromSeconds(5);

    private static ServiceException Unclear(Exception? inner = null) =>
        new("Google прислал непонятный ответ. Попробуйте ещё раз.", inner);
}
