using System.Security.Cryptography;

namespace PhotoMarket.Core;

internal static class VerifiedDownload
{
    private const int BufferSize = 256 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Downloads a file and checks its size and hash: a file with different content never appears at <paramref name="target"/>.</summary>
    /// <param name="progress">A fraction from 0 to 1.</param>
    /// <exception cref="InvalidDataException">The content does not match what was expected.</exception>
    /// <exception cref="TimeoutException">The server stopped responding.</exception>
    public static async Task SaveAsync(HttpMessageHandler? handler, HttpRequestMessage request, string target,
        long size, string sha256, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = $"{target}.{Guid.NewGuid():N}.part";
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            idle.CancelAfter(IdleTimeout);
            using var http = new HttpClient(handler ?? new SocketsHttpHandler(), disposeHandler: handler is null) { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            response.EnsureSuccessStatusCode();

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(idle.Token))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
            {
                var buffer = new byte[BufferSize];
                for (long done = 0; await input.ReadAsync(buffer, idle.Token) is var read and > 0;)
                {
                    idle.CancelAfter(IdleTimeout);
                    done += read;
                    if (done > size)
                        break;
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), idle.Token);
                    progress?.Report((double)done / size);
                }
            }
            if (!Convert.ToHexStringLower(hash.GetHashAndReset()).Equals(sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Скачанный файл не совпал с ожидаемым и удалён. Попробуйте ещё раз.");
            File.Move(temp, target, overwrite: true);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Сервер перестал отвечать.", ex);
        }
        finally
        {
            await Sandbox.DeleteTempAsync(temp);
        }
    }
}
