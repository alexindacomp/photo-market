using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using PhotoMarket.Core;

namespace PhotoMarket.Mcp;

/// <summary>
/// Tools for Claude and ChatGPT. Only the sandbox and connected drives are available: a model can be tricked
/// by text inside a file or page, so the rest of the disk must not be open to it.
/// </summary>
/// <param name="drives">The list of external drives at the time of the call.</param>
public sealed class PhotoTools(Sandbox sandbox, Ffmpeg ffmpeg, PhotoAi ai, Func<IReadOnlyList<ExternalDrive>> drives)
{
    private const int MaxListed = 200;
    private const int MaxImageBytes = 700_000; // Claude Desktop does not accept answers larger than a megabyte, and base64 adds a third.
    private const string PathsHelp = "Пути из list_files";

    private readonly MediaCompressor _compressor = new(sandbox, ffmpeg);

    [Description("Показывает SD-карты и USB-накопители, подключённые к компьютеру.")]
    public string ListDevices()
    {
        var found = drives();
        return found.Count == 0 ? "Накопители не подключены."
            : string.Join('\n', found.Select(d => $"{d.Root} | {d.DisplayName} | {FileSize.Format(d.TotalSize)}"));
    }

    [Description("Перечисляет фото, видео и аудио, новые сверху. Строка ответа: путь | тип | размер | дата изменения.")]
    public string ListFiles(
        [Description("Папка на накопителе из list_devices или папка внутри сендбокса. Без неё показывается весь сендбокс.")] string? folder = null,
        [Description("Только файлы этого типа")] MediaKind? kind = null,
        [Description("Часть имени файла")] string? search = null,
        [Description("Сколько файлов показать, до 200")] int limit = 50,
        CancellationToken ct = default)
    {
        var root = string.IsNullOrWhiteSpace(folder) ? sandbox.Root : Allowed(folder);
        if (!Directory.Exists(root))
            throw new McpException($"Папки нет: {root}");

        var found = new List<MediaItem>();
        foreach (var item in MediaScanner.Enumerate(root))
        {
            ct.ThrowIfCancellationRequested();
            if ((kind is null || item.Kind == kind) && (string.IsNullOrEmpty(search) || item.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)))
                found.Add(item);
        }
        if (found.Count == 0)
            return $"Подходящих файлов нет. Папка: {root}";

        var shown = found.OrderByDescending(i => i.ModifiedUtc).Take(Math.Clamp(limit, 1, MaxListed)).ToList();
        var text = new StringBuilder($"Найдено: {found.Count}, показано: {shown.Count}.\n");
        foreach (var item in shown)
            text.Append($"{item.Path} | {item.Kind} | {item.SizeText} | {item.ModifiedUtc.ToLocalTime():yyyy-MM-dd HH:mm}\n");
        return text.ToString();
    }

    [Description("Показывает уменьшенную копию фото и его размер в пикселях.")]
    public async Task<IEnumerable<ContentBlock>> ViewPhotoAsync(
        [Description("Путь из list_files")] string path, CancellationToken ct = default)
    {
        var item = Open(path);
        if (item.Kind != MediaKind.Photo)
            throw new McpException("Посмотреть можно только фото.");
        try
        {
            var (width, height) = await PhotoCodec.ReadSizeAsync(item.Path, ct);
            for (var side = 1024; ; side = side * 3 / 4)
            {
                var image = await PhotoCodec.DecodeAsync(item.Path, side, ct);
                var (bytes, type) = await EncodeAsync(image, item.Path, ct);
                if (bytes.Length <= MaxImageBytes || side < 200)
                    return
                    [
                        new TextContentBlock { Text = $"{item.Name}: {width}×{height} пикселей, {item.SizeText}. Ниже копия {image.Width}×{image.Height}." },
                        ImageContentBlock.FromBytes(bytes, type),
                    ];
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            throw new McpException(ex.Message, ex);
        }
    }

    [Description("Копирует файлы с накопителя в сендбокс. Дубли пропускаются, на накопителе ничего не меняется.")]
    public async Task<string> ImportFilesAsync(
        [Description(PathsHelp)] string[] paths, IProgress<ProgressNotificationValue> progress, CancellationToken ct = default)
    {
        var results = await sandbox.ImportAsync(OpenAll(paths), new Reporter(progress), ct);
        return Lines(results.Select(r => r.Status switch
        {
            ImportStatus.Imported => $"Добавлен: {r.Path}",
            ImportStatus.Duplicate => $"Уже был: {r.Path}",
            _ => $"Ошибка: {r.Source}: {r.Error}",
        }));
    }

    [Description("Поворачивает, отражает и обрезает фото, меняет свет и цвет. Сначала поворот, потом отражение, потом обрезка. Сохраняет копию в сендбокс.")]
    public async Task<string> EditPhotoAsync(
        [Description("Путь из list_files")] string path,
        [Description("Поворот по часовой стрелке: 0, 90, 180 или 270")] int rotate = 0,
        [Description("Отразить по горизонтали")] bool mirror = false,
        [Description("Левый край кадра в процентах ширины повёрнутого фото")] double cropLeft = 0,
        [Description("Верхний край кадра в процентах высоты")] double cropTop = 0,
        [Description("Ширина кадра в процентах ширины")] double cropWidth = 100,
        [Description("Высота кадра в процентах высоты")] double cropHeight = 100,
        [Description("Яркость от -100 до 100")] double brightness = 0,
        [Description("Контраст от -100 до 100")] double contrast = 0,
        [Description("Насыщенность от -100 до 100, при -100 фото чёрно-белое")] double saturation = 0,
        [Description("Теплота от -100 (холоднее) до 100 (теплее)")] double warmth = 0,
        CancellationToken ct = default)
    {
        if (rotate is not (0 or 90 or 180 or 270))
            throw new McpException("rotate может быть 0, 90, 180 или 270.");
        if (!(cropLeft >= 0 && cropTop >= 0 && cropWidth > 0 && cropHeight > 0 && cropLeft + cropWidth <= 100.001 && cropTop + cropHeight <= 100.001))
            throw new McpException("Кадр выходит за края фото. Все значения в процентах, а сумма отступа и размера не больше 100.");
        foreach (var value in (double[])[brightness, contrast, saturation, warmth])
        {
            if (value is not (>= -100 and <= 100))
                throw new McpException("Яркость, контраст, насыщенность и теплота задаются от -100 до 100.");
        }
        var item = Open(path);
        if (item.Kind != MediaKind.Photo)
            throw new McpException("Изменить можно только фото.");

        var edit = new PhotoEdit
        {
            QuarterTurns = rotate / 90,
            Mirrored = mirror,
            Crop = new CropRect(cropLeft / 100, cropTop / 100, cropWidth / 100, cropHeight / 100),
            Brightness = brightness,
            Contrast = contrast,
            Saturation = saturation,
            Warmth = warmth,
        };
        try
        {
            return "Сохранено: " + await PhotoEditor.SaveAsync(sandbox, item, edit,
                (_, _) => throw new NotSupportedException("Надпись рисует только окно программы."), ct);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            throw new McpException(ex.Message, ex);
        }
    }

    [Description("Уменьшает вес фото, видео и аудио. Сохраняет копии в сендбокс.")]
    public async Task<string> CompressFilesAsync(
        [Description(PathsHelp)] string[] paths, IProgress<ProgressNotificationValue> progress,
        [Description("Качество фото от 1 до 100")] int photoQuality = 80,
        [Description("Предел длинной стороны фото в пикселях, 0 оставляет размер")] int photoMaxSide = 2560,
        [Description("Уровень для видео и аудио: Quality до 1920 пикселей, Balanced до 1280, Smallest до 854")] CompressionLevel level = CompressionLevel.Balanced,
        CancellationToken ct = default)
    {
        var options = new CompressionOptions(Math.Clamp(photoQuality, 1, 100), photoMaxSide > 0 ? photoMaxSide : null, level);
        var results = await _compressor.CompressAsync(OpenAll(paths), options, new Reporter(progress), ct);
        return Lines(results.Select(r => r.Status switch
        {
            CompressionStatus.Compressed => $"Сжат: {r.Path} (было {r.Source.SizeText}, стало {FileSize.Format(r.ResultSize)})",
            CompressionStatus.NotSmaller => $"Уже сжат, копия не создана: {r.Source.Path}",
            _ => $"Ошибка: {r.Source.Path}: {r.Error}",
        }));
    }

    [Description("Оставляет на фото главный объект, а фон делает прозрачным. Сохраняет PNG в сендбокс. Считает на этом компьютере.")]
    public Task<string> RemoveBackgroundAsync(
        [Description(PathsHelp)] string[] paths, IProgress<ProgressNotificationValue> progress, CancellationToken ct = default) =>
        RunAiAsync(paths, new AiRequest(AiTool.RemoveBackground), progress, ct);

    [Description("Увеличивает маленькие фото и дорисовывает чёткость. Сохраняет копии в сендбокс. Считает на этом компьютере.")]
    public Task<string> UpscalePhotosAsync(
        [Description(PathsHelp)] string[] paths, IProgress<ProgressNotificationValue> progress,
        [Description("Во сколько раз увеличить: 2 или 4")] int scale = 2, CancellationToken ct = default) =>
        scale is 2 or 4
            ? RunAiAsync(paths, new AiRequest(AiTool.Upscale, Scale: scale), progress, ct)
            : throw new McpException("scale может быть 2 или 4.");

    [Description("Убирает цифровой шум с тёмных и зернистых фото. Сохраняет копии в сендбокс. Считает на этом компьютере.")]
    public Task<string> ReduceNoiseAsync(
        [Description(PathsHelp)] string[] paths, IProgress<ProgressNotificationValue> progress,
        [Description("Сила от 1 до 100. Чем больше, тем глаже мелкие детали")] int strength = 70, CancellationToken ct = default) =>
        RunAiAsync(paths, new AiRequest(AiTool.Denoise, Strength: strength), progress, ct);

    private async Task<string> RunAiAsync(
        string[] paths, AiRequest request, IProgress<ProgressNotificationValue> progress, CancellationToken ct)
    {
        try
        {
            var results = await ai.ProcessAsync(OpenAll(paths), request, new Reporter(progress), ct);
            return Lines(results.Select(r => r.Path is not null ? $"Сохранено: {r.Path}" : $"Ошибка: {r.Source.Path}: {r.Error}"));
        }
        catch (MediaProcessingException ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private IReadOnlyList<MediaItem> OpenAll(string[] paths) =>
        paths.Length == 0 ? throw new McpException("Передайте хотя бы один путь.") : [.. paths.Select(Open)];

    private MediaItem Open(string path) =>
        MediaItem.FromPath(Allowed(path)) ?? throw new McpException($"Файла нет, или это не фото, видео или аудио: {path}");

    /// <summary>Checks a path before touching the disk: otherwise a foreign network address would already get a request.</summary>
    private string Allowed(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path, sandbox.Root);
        }
        catch (ArgumentException)
        {
            throw new McpException($"Неверный путь: {path}");
        }
        return full.Equals(sandbox.Root, StringComparison.OrdinalIgnoreCase) || sandbox.Contains(full)
            || drives().Any(d => (full + Path.DirectorySeparatorChar).StartsWith(
                Path.TrimEndingDirectorySeparator(d.Root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            ? full
            : throw new McpException("Доступны только сендбокс и подключённые накопители. Другие файлы пользователь может добавить в сендбокс в окне PhotoMarket.");
    }

    private async Task<(byte[] Bytes, string Type)> EncodeAsync(PixelImage image, string source, CancellationToken ct)
    {
        var temp = sandbox.NewTempPath();
        try
        {
            var extension = await PhotoCodec.EncodeAsync(image, source, temp, 80, ct);
            return (await File.ReadAllBytesAsync(temp, ct), extension == ".png" ? "image/png" : "image/jpeg");
        }
        finally
        {
            await Sandbox.DeleteTempAsync(temp);
        }
    }

    private static bool IsExpected(Exception ex) => ex is MediaProcessingException or IOException or UnauthorizedAccessException;

    private static string Lines(IEnumerable<string> lines) => string.Join('\n', lines);

    private sealed class Reporter(IProgress<ProgressNotificationValue> target) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => target.Report(new ProgressNotificationValue
        {
            Progress = (float)(value.Fraction * 100),
            Total = 100,
            Message = $"{value.Done + 1} из {value.Total}: {value.CurrentName}",
        });
    }
}
