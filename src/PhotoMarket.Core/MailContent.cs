using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;

namespace PhotoMarket.Core;

public sealed record MailDraft(IReadOnlyList<string> To, string Subject, string Text, IReadOnlyList<MediaItem> Files)
{
    /// <summary>Parses addresses separated by commas, semicolons or spaces.</summary>
    /// <returns>null if at least one address is invalid.</returns>
    public static IReadOnlyList<string>? ParseRecipients(string text)
    {
        var parts = text.Split([',', ';', ' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts.All(p => MailAddress.TryCreate(p, out var a) && a.Address == p && a.Host.Contains('.'))
            ? parts : null;
    }
}

/// <summary>A message in the RFC 822 format. Attachments are read from disk while sending and do not take up memory.</summary>
internal sealed class MailContent : HttpContent
{
    private const int LineBytes = 57; // Gives a base64 line of 76 characters.
    private const int BlockBytes = LineBytes * 1024;

    private readonly List<(byte[] Header, MediaItem? File)> _parts = [];
    private readonly byte[] _end;
    private readonly IProgress<double>? _progress;

    public MailContent(MailDraft draft, string? from, IProgress<double>? progress)
    {
        _progress = progress;
        var boundary = "pm_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var head = new StringBuilder();
        if (from?.Contains('@') is true)
            head.Append($"From: {from}\r\n");
        head.Append($"To: {string.Join(", ", draft.To)}\r\n")
            .Append($"Subject: {EncodeWords(draft.Subject)}\r\n")
            .Append("MIME-Version: 1.0\r\n")
            .Append($"Content-Type: multipart/mixed; boundary=\"{boundary}\"\r\n\r\n")
            .Append($"--{boundary}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n")
            .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(draft.Text), Base64FormattingOptions.InsertLineBreaks))
            .Append("\r\n");
        _parts.Add((Encoding.ASCII.GetBytes(head.ToString()), null));
        foreach (var file in draft.Files)
        {
            var name = Uri.EscapeDataString(file.Name);
            _parts.Add((Encoding.ASCII.GetBytes(
                $"--{boundary}\r\nContent-Type: {TypeOf(file)}\r\nContent-Transfer-Encoding: base64\r\n"
                + $"Content-Disposition: attachment; filename*=UTF-8''{name}\r\n\r\n"), file));
        }
        _end = Encoding.ASCII.GetBytes($"--{boundary}--\r\n");
        Headers.ContentType = new("message/rfc822");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        var total = Math.Max(1, _parts.Sum(p => p.File?.Size ?? 0));
        long done = 0;
        var buffer = new byte[BlockBytes];
        foreach (var (header, file) in _parts)
        {
            await stream.WriteAsync(header, ct);
            if (file is null)
                continue;
            await using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, BlockBytes, useAsync: true);
            if (input.Length != file.Size)
                throw new IOException($"Файл изменился во время отправки: {file.Name}");
            for (int read; (read = await input.ReadAtLeastAsync(buffer, BlockBytes, throwOnEndOfStream: false, ct)) > 0;)
            {
                var text = Convert.ToBase64String(buffer, 0, read, Base64FormattingOptions.InsertLineBreaks) + "\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(text), ct);
                done += read;
                _progress?.Report((double)done / total);
            }
        }
        await stream.WriteAsync(_end, ct);
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _end.Length + _parts.Sum(p => p.Header.Length + (p.File is { } file ? EncodedSize(file.Size) : 0));
        return true;
    }

    private static long EncodedSize(long size) => (size + 2) / 3 * 4 + (size + LineBytes - 1) / LineBytes * 2;

    /// <summary>Encodes the subject by RFC 2047 in pieces of up to 75 characters without splitting characters. Line breaks are removed.</summary>
    private static string EncodeWords(string text)
    {
        var words = new List<string>();
        var bytes = new List<byte>();
        foreach (var rune in text.ReplaceLineEndings(" ").EnumerateRunes())
        {
            var encoded = Encoding.UTF8.GetBytes(rune.ToString());
            if (bytes.Count + encoded.Length > 45)
                Flush();
            bytes.AddRange(encoded);
        }
        Flush();
        return string.Join("\r\n ", words);

        void Flush()
        {
            if (bytes.Count > 0)
                words.Add($"=?utf-8?B?{Convert.ToBase64String([.. bytes])}?=");
            bytes.Clear();
        }
    }

    private static string TypeOf(MediaItem file) => Path.GetExtension(file.Name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".heic" => "image/heic",
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".mp3" => "audio/mpeg",
        ".m4a" => "audio/mp4",
        ".wav" => "audio/wav",
        _ => "application/octet-stream",
    };
}
