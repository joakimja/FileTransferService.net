namespace FileTransferServiceApi.Services;

public static class FileDownloadService
{
    public static async Task<HttpResponseMessage> DownloadAsync(HttpClient client, string remoteFileName, string outputPath, CancellationToken cancellationToken = default)
    {
        var response = await client.GetAsync($"/api/v1/files/{Uri.EscapeDataString(remoteFileName)}/chunks", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return response;
        }

        try
        {
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/x-ndjson", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Download response has an unexpected content type.");
            }

            var fullPath = Path.GetFullPath(outputPath);
            var directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            var tempPath = Path.Combine(directory, $".file-transfer-{Guid.NewGuid():N}.tmp");
            var temp = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            try
            {
                await using (temp)
                await using (var body = await response.Content.ReadAsStreamAsync(cancellationToken))
                {
                    var first = await ChunkedFileTransfer.ReceivePartsAsync(body, temp, long.MaxValue, cancellationToken);
                    if (!string.Equals(first.FileName, Path.GetFileName(remoteFileName), StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("Download response refers to a different file.");
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempPath, fullPath, true);
            }
            finally
            {
                File.Delete(tempPath);
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}