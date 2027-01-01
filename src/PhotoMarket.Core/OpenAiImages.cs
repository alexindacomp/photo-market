using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhotoMarket.Core;

/// <summary>Changes a photo from a text description through the OpenAI API. A copy of the photo without coordinates goes to OpenAI.</summary>
public sealed class OpenAiImages(Sandbox sandbox, HttpMessageHandler? handler = null)
{
    private const string Model = "gpt-image-2.6-flare";
    private const int MaxSentSide = 2048;
    private const int SizeStep = 16; // The sides of the result must be divisible by 16.
    private const double MinPixels = 655_360, MaxPixels = 2560 * 1440;
    private const int JpegQuality = 92;
    private static readonly Uri Endpoint = new("https://api.openai.com/v1/images/edits");

    /// <returns>The path to the new file in the sandbox.</returns>
    public async Task<string> EditAsync(string apiKey, MediaItem item, string prompt, CancellationToken ct = default)
    {
        var ready = sandbox.NewTempPath();
        try
        {
            var result = await RedrawAsync(apiKey, await PhotoCodec.DecodeAsync(item.Path, MaxSentSide, ct), item, prompt, ct);
            var extension = await PhotoCodec.EncodeAsync(result, item.Path, ready, JpegQuality, ct);
            return sandbox.CommitResult(ready, ResultKind.Described, item.Name, extension, DateTime.UtcNow);
        }
        finally
        {
            await Sandbox.DeleteTempAsync(ready);
        }
    }

    /// <summary>Changes a photo that is already in memory.</summary>
    /// <param name="item">The file the photo came from: the date taken is read from it.</param>
    public async Task<PixelImage> RedrawAsync(string apiKey, PixelImage source, MediaItem item, string prompt, CancellationToken ct = default)
    {
        string sent = sandbox.NewTempPath(), received = sandbox.NewTempPath();
        try
        {
            source = source.Shrink(MaxSentSide);
            var png = await PhotoCodec.EncodeAsync(source, item.Path, sent, JpegQuality, ct) == ".png";
            await File.WriteAllBytesAsync(received, await RequestAsync(apiKey, sent, png, prompt, SizeFor(source.Width, source.Height), ct), ct);
            return await PhotoCodec.DecodeAsync(received, null, ct);
        }
        finally
        {
            await Task.WhenAll(new[] { sent, received }.Select(Sandbox.DeleteTempAsync));
        }
    }

    /// <summary>The size of the result with the proportions of the source. For very elongated photos the model chooses the size.</summary>
    internal static string SizeFor(int width, int height)
    {
        if (Math.Max(width, height) > 3 * Math.Min(width, height))
            return "auto";
        var pixels = (double)width * height;
        var scale = Math.Sqrt(Math.Clamp(pixels, MinPixels * 1.1, MaxPixels * 0.95) / pixels); // A margin for rounding the sides.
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
            { image, "image[]", png ? "photo.png" : "photo.jpg" }, // OpenAI does not need to know the real file name.
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = form };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        try
        {
            // No retries: every attempt may be paid.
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
