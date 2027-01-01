using Microsoft.ML.OnnxRuntime;

namespace PhotoMarket.Core;

public enum AiTool { RemoveBackground, Upscale, Denoise }

/// <param name="Scale">Во сколько раз увеличить: 2 или 4.</param>
/// <param name="Strength">Сила шумоподавления, 1–100.</param>
public sealed record AiRequest(AiTool Tool, int Scale = 2, int Strength = 70);

public sealed record AiResult(MediaItem Source, string? Path = null, string? Error = null);

/// <summary>AI-инструменты для фото. Всё считается на этом компьютере, в сеть ничего не уходит.</summary>
public sealed class PhotoAi(Sandbox sandbox, AiModelStore models)
{
    private const int JpegQuality = 92;
    private const int BackgroundSide = 1024;
    private const long MaxResultPixels = 100_000_000;
    private const long GB = 1024L * 1024 * 1024;

    private static readonly AiModel Background = new(
        "birefnet-lite-fp16.onnx",
        new Uri("https://huggingface.co/onnx-community/BiRefNet_lite-ONNX/resolve/de15b22ba131738a16dff04aab8bdf8dc32e3ac1/onnx/model_fp16.onnx"),
        114_538_221, "d39b897ceb16ae654c1731f3dba0cf9b368d9cae74b5a57459b455cc8bfec402");

    private static readonly AiModel Enhancer = new(
        "realesr-general-x4v3.onnx",
        new Uri("https://huggingface.co/jonathanst29/tinier-upscale-models/resolve/899dc1e4b22bbf1955c2f1739c085edc080cb366/realesr-general-x4v3.onnx"),
        4_866_396, "924ebad6532777303582d4ce7811849b88869231a3ae7093e0f21200249df8d5");

    private readonly SemaphoreSlim _lock = new(1, 1); // Две модели сразу могут не поместиться в память.

    public static AiModel ModelFor(AiTool tool) => tool == AiTool.RemoveBackground ? Background : Enhancer;

    /// <summary>Обрабатывает фото по одному. Модель загружается один раз и выгружается в конце.</summary>
    public async Task<IReadOnlyList<AiResult>> ProcessAsync(
        IReadOnlyList<MediaItem> items, AiRequest request,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        if (request.Scale is not (2 or 4))
            throw new ArgumentOutOfRangeException(nameof(request), "Увеличить можно в 2 или 4 раза.");
        var model = ModelFor(request.Tool);
        if (!models.IsInstalled(model))
            throw new MediaProcessingException("Модель для этого инструмента ещё не скачана. Откройте в PhotoMarket меню «AI» и скачайте её.");

        await _lock.WaitAsync(ct);
        try
        {
            return await Task.Run(async () =>
            {
                using var session = OpenSession(model);
                var results = new List<AiResult>(items.Count);
                for (var i = 0; i < items.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (item, index) = (items[i], i);
                    void Report(double fraction) => progress?.Report(
                        new OperationProgress(index, items.Count, item.Name, (index + fraction) / items.Count));
                    Report(0);
                    results.Add(await ProcessOneAsync(session, item, request, Report, ct));
                }
                return results;
            }, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    private AiSession OpenSession(AiModel model)
    {
        try
        {
            return new AiSession(models.PathOf(model), model == Background
                ? new AiNeeds(GpuCommit: 9 * GB, CpuCommit: 7 * GB, CpuPhysical: 6 * GB)
                : new AiNeeds(GpuCommit: GB, CpuCommit: GB, CpuPhysical: GB / 2));
        }
        catch (OnnxRuntimeException ex)
        {
            throw new MediaProcessingException("Не удалось загрузить модель. Удалите её файл и скачайте снова: " + models.PathOf(model), ex);
        }
    }

    private async Task<AiResult> ProcessOneAsync(
        AiSession session, MediaItem item, AiRequest request, Action<double> report, CancellationToken ct)
    {
        var temp = sandbox.NewTempPath();
        try
        {
            if (item.Kind != MediaKind.Photo)
                throw new MediaProcessingException("AI-инструменты работают только с фото.");
            var source = await PhotoCodec.DecodeAsync(item.Path, null, ct);
            var (image, kind) = request.Tool switch
            {
                AiTool.RemoveBackground => (RemoveBackground(session, source, ct), ResultKind.BackgroundRemoved),
                AiTool.Upscale => (Enhance(session, source, request.Scale, 1, report, ct), ResultKind.Upscaled),
                _ => (Enhance(session, source, 1, Math.Clamp(request.Strength, 1, 100) / 100.0, report, ct), ResultKind.Denoised),
            };
            var extension = await PhotoCodec.EncodeAsync(image, item.Path, temp, JpegQuality, ct);
            return new AiResult(item, sandbox.CommitResult(temp, kind, item.Name, extension, item.ModifiedUtc));
        }
        catch (Exception ex) when (ex is MediaProcessingException or IOException or UnauthorizedAccessException)
        {
            return new AiResult(item, Error: ex.Message);
        }
        catch (OnnxRuntimeException ex)
        {
            return new AiResult(item, Error: "Модель не справилась с этим фото. " + ex.Message);
        }
        finally
        {
            await Sandbox.DeleteTempAsync(temp);
        }
    }

    private static PixelImage RemoveBackground(AiSession session, PixelImage source, CancellationToken ct)
    {
        var logits = session.Run(AiPixels.ToNormalized(source, BackgroundSide), [1, 3, BackgroundSide, BackgroundSide], ct);
        return AiPixels.CutOut(source, logits, BackgroundSide);
    }

    private static PixelImage Enhance(
        AiSession session, PixelImage source, int scale, double strength, Action<double> report, CancellationToken ct)
    {
        if ((long)source.Width * source.Height * scale * scale > MaxResultPixels)
            throw new MediaProcessingException($"Результат получится больше {MaxResultPixels / 1_000_000} мегапикселей. Фото уже достаточно большое.");
        return AiPixels.Enhance(source, scale, strength,
            tile => session.Run(tile, [1, 3, AiPixels.TileSide, AiPixels.TileSide], ct), report, ct);
    }
}