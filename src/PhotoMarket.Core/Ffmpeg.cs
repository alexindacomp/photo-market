using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PhotoMarket.Core;

public sealed partial class Ffmpeg
{
    private const string SoftwareEncoder = "libx264";
    private static readonly string[] HardwareEncoders = ["h264_nvenc", "h264_qsv", "h264_amf"];

    private readonly string? _executable;
    private readonly Lazy<Task<string>> _encoder;

    public Ffmpeg(string? executable)
    {
        _executable = executable;
        _encoder = new Lazy<Task<string>>(DetectEncoderAsync);
    }

    public bool IsAvailable => _executable is not null;

    public string? Executable => _executable;

    /// <summary>Takes ffmpeg.exe from PHOTOMARKET_FFMPEG, otherwise looks next to the program, then in PATH.</summary>
    public static Ffmpeg Locate()
    {
        if (Environment.GetEnvironmentVariable("PHOTOMARKET_FFMPEG") is { Length: > 0 } chosen && File.Exists(chosen))
            return new Ffmpeg(chosen);
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Path.IsPathFullyQualified)
            .Prepend(AppContext.BaseDirectory);
        return new Ffmpeg(folders.Select(f => Path.Combine(f, "ffmpeg.exe")).FirstOrDefault(File.Exists));
    }

    public async Task<string> EncodeVideoAsync(
        string source, string target, CompressionLevel level, Action<double>? report, CancellationToken ct)
    {
        var encoder = await _encoder.Value.WaitAsync(ct);
        try
        {
            await RunAsync(VideoArguments(source, target, level, encoder), report, ct);
        }
        catch (MediaProcessingException) when (encoder != SoftwareEncoder)
        {
            // The graphics card does not accept some sizes and formats, the processor always handles them.
            await RunAsync(VideoArguments(source, target, level, SoftwareEncoder), report, ct);
        }
        return ".mp4";
    }

    public async Task<string> EncodeAudioAsync(
        string source, string target, CompressionLevel level, Action<double>? report, CancellationToken ct)
    {
        var bitrate = level switch
        {
            CompressionLevel.Quality => "192k",
            CompressionLevel.Balanced => "128k",
            _ => "64k",
        };
        await RunAsync(
            ["-i", source, "-map", "0:a:0", "-map_metadata", "-1", "-c:a", "aac", "-b:a", bitrate, "-f", "ipod", target],
            report, ct);
        return ".m4a";
    }

    private static string[] VideoArguments(string source, string target, CompressionLevel level, string encoder)
    {
        var (side, quality) = level switch
        {
            CompressionLevel.Quality => (1920, "23"),
            CompressionLevel.Balanced => (1280, "26"),
            _ => (854, "30"),
        };
        string[] rate = encoder switch
        {
            "h264_nvenc" => ["-preset", "p4", "-rc", "vbr", "-cq", quality, "-b:v", "0"],
            "h264_qsv" => ["-global_quality", quality],
            "h264_amf" => ["-rc", "cqp", "-qp_i", quality, "-qp_p", quality],
            _ => ["-preset", "veryfast", "-crf", quality],
        };
        var scale = $"scale=w='if(gte(iw,ih),trunc(min(iw,{side})/2)*2,-2)':h='if(gte(iw,ih),-2,trunc(min(ih,{side})/2)*2)',format=yuv420p";
        return
        [
            "-i", source, "-map", "0:v:0", "-map", "0:a:0?", "-map_metadata", "-1", "-vf", scale,
            "-c:v", encoder, .. rate, "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", "-f", "mp4", target,
        ];
    }

    private async Task<string> DetectEncoderAsync()
    {
        foreach (var encoder in HardwareEncoders)
        {
            try
            {
                await RunAsync(
                    ["-f", "lavfi", "-i", "color=black:s=640x360:r=25", "-frames:v", "5", "-c:v", encoder, "-f", "null", "-"],
                    null, CancellationToken.None);
                return encoder;
            }
            catch (MediaProcessingException) { }
        }
        return SoftwareEncoder;
    }

    private async Task RunAsync(IEnumerable<string> arguments, Action<double>? report, CancellationToken ct)
    {
        if (_executable is null)
            throw new MediaProcessingException("Для видео и аудио нужен FFmpeg, но он не найден.");

        var start = new ProcessStartInfo(_executable)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in (string[])["-hide_banner", "-nostdin", "-y", "-nostats", "-progress", "pipe:1", .. arguments])
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new MediaProcessingException("Не удалось запустить FFmpeg.");
        var duration = TimeSpan.Zero;
        var lastError = "";

        async Task ReadErrorsAsync()
        {
            while (await process.StandardError.ReadLineAsync() is { } line)
            {
                if (duration == TimeSpan.Zero && DurationPattern().Match(line) is { Success: true } match)
                    TimeSpan.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out duration);
                if (!string.IsNullOrWhiteSpace(line))
                    lastError = line.Trim();
            }
        }

        async Task ReadProgressAsync()
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (report is not null && duration > TimeSpan.Zero
                    && line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(12), CultureInfo.InvariantCulture, out var microseconds))
                    report(Math.Clamp(microseconds / duration.TotalMicroseconds, 0, 1));
            }
        }

        var readers = Task.WhenAll(ReadErrorsAsync(), ReadProgressAsync());
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        await readers;
        if (process.ExitCode != 0)
            throw new MediaProcessingException($"FFmpeg: {lastError}");
    }

    [GeneratedRegex(@"Duration: (\d+:\d+:\d+\.\d+)")]
    private static partial Regex DurationPattern();
}
