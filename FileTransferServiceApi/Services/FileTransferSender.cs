using System.Net.Http.Json;
using FileTransferServiceApi.Models;

namespace FileTransferServiceApi.Services;

public static class FileTransferSender
{
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, Stream source, string fileName, CancellationToken cancellationToken = default)
    {
        var length = source.Length - source.Position;
        var sizeCheck = await client.PostAsJsonAsync("/api/v1/files/size-check", new FileSizeCheckRequest(length), cancellationToken);
        if (!sizeCheck.IsSuccessStatusCode)
        {
            return sizeCheck;
        }
        sizeCheck.Dispose();

        if (source.Length - source.Position != length)
        {
            throw new IOException("File size changed after the size check.");
        }

        if (length > 0 && length <= ChunkedFileTransfer.RawPartBytes)
        {
            var bytes = new byte[(int)length];
            await source.ReadExactlyAsync(bytes, cancellationToken);
            return await client.PostAsJsonAsync("/api/v1/files", new FileTransferRequest(fileName, Convert.ToBase64String(bytes)), cancellationToken);
        }

        using var content = ChunkedFileTransfer.CreateContent(source, fileName);
        return await client.PostAsync("/api/v1/files/chunks", content, cancellationToken);
    }
}