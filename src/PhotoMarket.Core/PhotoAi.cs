using Microsoft.ML.OnnxRuntime;

namespace PhotoMarket.Core;

public enum AiTool { RemoveBackground, Upscale, Denoise, RemoveObject }

/// <param name="Scale">How many times to enlarge: 2 or 4.</param>
/// <param name="Strength">Noise reduction strength, 1–100.</param>
public sealed record AiRequest(AiTool Tool, int Scale = 2, int Strength = 70);

public sealed record AiResult(MediaItem Source, string? Path = null, string? Error = null);

/// <summary>AI tools for photos. Everything runs on this computer, nothing goes to the network.</summary>
public sealed class PhotoAi(Sandbox sandbox, AiModelStore models)
{
    private const int JpegQuality = 92;
    private const int BackgroundSide = 1024;
    private const long MaxResultPixels = 100_000_000;

    private readonly SemaphoreSlim _lock = new(1, 1); // Two models at once may not fit in memory.
    private (AiModel Model, AiSession Session)? _ready; // Removing objects is done several times in a row, and loading takes longer than the work.

    /// <summary>Upscales or reduces noise in a photo that is already in memory.</summary>
    public Task<PixelImage> ApplyAsync(PixelImage source, AiRequest request, IProgress<double>? progress = null, CancellationToken ct = default) =>
        UseModelAsync(request.Tool, session => request.Tool switch
        {
            AiTool.Upscale => Enhance(session, source, request.Scale, 1, f => progress?.Report(f), ct),
            AiTool.Denoise => Enhance(session, source, 1, Math.Clamp(request.Strength, 1, 100) / 100.0, f => progress?.Report(f), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        }, ct);

    /// <summary>Finds the main subject, so that the background can be blurred, removed or replaced.</summary>
    public Task<SubjectMask> FindSubjectAsync(PixelImage source, CancellationToken ct = default) =>
        UseModelAsync(AiTool.RemoveBackground, session => FindSubject(session, source, ct), ct);

    /// <summary>Removes what is painted over and continues the surroundings. The model stays in memory until <see cref="ReleaseAsync"/>.</summary>
    /// <param name="mask">Made by <see cref="PhotoInpainting.ToMask"/>.</param>
    public Task<PixelImage> RemoveObjectAsync(PixelImage source, byte[] mask, CancellationToken ct = default) =>
        UseModelAsync(AiTool.RemoveObject, session => PhotoInpainting.Remove(source, mask, (image, hole) =>
            session.Run([(image, [1, 3, PhotoInpainting.Side, PhotoInpainting.Side]), (hole, [1, 1, PhotoInpainting.Side, PhotoInpainting.Side])], ct)),
            ct, keepReady: true);

    /// <summary>Frees the memory of a model that was kept for the next use.</summary>
    public async Task ReleaseAsync()
    {
        await _lock.WaitAsync();
        DropReady();
        _lock.Release();
    }

    /// <summary>Processes photos one by one. The model is loaded once and unloaded at the end.</summary>
    public async Task<IReadOnlyList<AiResult>> ProcessAsync(
        IReadOnlyList<MediaItem> items, AiRequest request,
        IProgress<OperationProgress>? progress = null, CancellationToken ct = default)
    {
        if (request.Tool == AiTool.RemoveObject)
            throw new ArgumentOutOfRangeException(nameof(request), "Объекты удаляются по одному фото.");
        if (request.Scale is not (2 or 4))
            throw new ArgumentOutOfRangeException(nameof(request), "Увеличить можно в 2 или 4 раза.");
        var model = models.Current(request.Tool);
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

    private async Task<T> UseModelAsync<T>(AiTool tool, Func<AiSession, T> use, CancellationToken ct, bool keepReady = false)
    {
        var model = models.Current(tool);
        if (!models.IsInstalled(model))
            throw new MediaProcessingException("Модель для этого инструмента ещё не скачана.");
        await _lock.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                var session = _ready is { } ready && ready.Model == model ? ready.Session : OpenSession(model);
                _ready = (model, session);
                try
                {
                    return use(session);
                }
                finally
                {
                    if (!keepReady)
                        DropReady();
                }
            }, ct);
        }
        catch (OnnxRuntimeException ex)
        {
            throw new MediaProcessingException("Модель не справилась с этим фото. " + ex.Message, ex);
        }
        finally
        {
            _lock.Release();
        }
    }

    private void DropReady()
    {
        _ready?.Session.Dispose();
        _ready = null;
    }

    private AiSession OpenSession(AiModel model)
    {
        DropReady();
        try
        {
            return new AiSession(models.PathOf(model), model.Needs);
        }
        catch (OnnxRuntimeException ex)
        {
            throw new MediaProcessingException("Не удалось загрузить модель. Удалите её в разделе «Настройки → AI-модели» и скачайте снова.", ex);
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
                AiTool.RemoveBackground => (PhotoBackground.Apply(source, FindSubject(session, source, ct), new BackgroundEdit(BackgroundMode.Remove)), ResultKind.BackgroundRemoved),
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

    private static SubjectMask FindSubject(AiSession session, PixelImage source, CancellationToken ct)
    {
        var logits = session.Run(AiPixels.ToNormalized(source, BackgroundSide), [1, 3, BackgroundSide, BackgroundSide], ct);
        return AiPixels.ToMask(logits, BackgroundSide);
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