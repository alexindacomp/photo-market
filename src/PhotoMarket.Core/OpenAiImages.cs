using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhotoMarket.Core;

/// <summary>Меняет фото по текстовому описанию через OpenAI API. Копия фото без координат уходит в OpenAI.</summary>
public sealed class OpenAiImages(Sandbox sandbox, HttpMessageHandler? handler = null)
{
    private const string Model = "gpt-image-2.6-flare";
    private const int MaxSentSide = 2048;
    private const int SizeStep = 16; // Стороны результата должны делиться на 16.
    private const double MinPixels = 655_360, MaxPixels = 2560 * 1440;
    private const int JpegQuality = 92;
    private static readonly Uri Endpoint = new("https://api.openai.com/v1/images/edits");

    /// <returns>Путь к новому файлу в сендбоксе.</returns>
    public async Task<string> EditAsync(string apiKey, MediaItem item, string prompt, CancellationToken ct = default)
    {
        string sent = sandbox.NewTempPath(), received = sandbox.NewTempPath(), ready = sandbox.NewTempPath();
        try
        {
            var source = await PhotoCodec.DecodeAsync(item.Path, MaxSentSide, ct);
            var png = await PhotoCodec.EncodeAsync(source, item.Path, sent, JpegQuality, ct) == ".png";
            await File.WriteAllBytesAsync(received, await RequestAsync(apiKey, sent, png, prompt, SizeFor(source.Width, source.Height), ct), ct);
            var extension = await PhotoCodec.EncodeAsync(await PhotoCodec.DecodeAsync(received, null, ct), item.Path, ready, JpegQuality, ct);
            return sandbox.CommitResult(ready, ResultKind.Described, item.Name, extension, DateTime.UtcNow);
        }
        finally
        {
            await Task.WhenAll(new[] { sent, received, ready }.Select(Sandbox.DeleteTempAsync));
        }
    }

    /// <summary>Размер результата с пропорциями исходника. Слишком вытянутым фото размер выбирает сама модель.</summary>
    internal static string SizeFor(int width, int height)
    {
        if (Math.Max(width, height) > 3 * Math.Min(width, height))
            return "auto";
        var pixels = (double)width * height;
        var scale = Math.Sqrt(Math.Clamp(pixels, MinPixels * 1.1, MaxPixels * 0.95) / pixels); // Запас на округление сторон.
        return $"{Round(width * scale)}x{Round(height * scale)}";

        static int Round(double side) => (int)Math.Round(side / SizeStep) * SizeStep;
    }

    private async Task<byte[]> RequestAsync(string apiKey, string photo, bool png, string prompt, string size, CancellationToken ct)
    {
        using var http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromMinutes(5) };
        var image = new ByteArrayContent(await File.ReadAllBytesAsync(photo, ct));
        image.Headers.ContentType = new MediaTypeHeaderValue(png ? "image/png" : "image/jpeg");
        using var form = new MultipartFormDataContent
        {
            { new StringContent(Model), "model" },
            { new StringContent(prompt), "prompt" },
            { new StringContent(size), "size" },
            { new StringContent("png"), "output_format" },
            { image, "image[]", png ? "photo.png" : "photo.jpg" }, // Настоящее имя файла OpenAI знать незачем.
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = form };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        try
        {
            // Повторов нет: каждая попытка может быть платной.
            using var response = await http.SendAsync(message, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw Error((int)response.StatusCode, body);
            return (string?)JsonNode.Parse(body)?["data"]?[0]?["b64_json"] is { } data
                ? Convert.FromBase64String(data)
                : throw new ServiceException("OpenAI не прислал изображение. Попробуйте ещё раз.");
        }
        catch (HttpRequestException ex)
        {
            throw new ServiceException($"Нет связи с OpenAI. {ex.Message}", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("OpenAI слишком долго не отвечает. Попробуйте позже.", ex);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentOutOfRangeException)
        {
            throw new ServiceException("OpenAI прислал непонятный ответ. Попробуйте ещё раз.", ex);
        }
    }

    private static ServiceException Error(int status, string body)
    {
        var details = ApiError.Read(body);
        return new ServiceException(status switch
        {
            401 => "Ключ OpenAI не подошёл. Проверьте его в настройках.",
            403 => $"OpenAI не даёт доступ к модели изображений. Возможно, нужно подтвердить организацию в консоли OpenAI. {details}",
            429 => $"Превышен лимит OpenAI или закончились средства. {details}",
            >= 500 => "Сервис OpenAI сейчас недоступен. Попробуйте позже.",
            _ when body.Contains("moderation_blocked", StringComparison.Ordinal) => "Фильтр OpenAI не пропустил эту просьбу или фото.",
            _ => $"OpenAI вернул ошибку. {details}",
        });
    }
}
