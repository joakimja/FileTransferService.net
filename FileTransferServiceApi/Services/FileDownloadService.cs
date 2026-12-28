using System.Net.Http.Headers;
using System.Text.Json;
using FileTransferServiceApi.Models;

namespace FileTransferServiceApi.Services;

public static class FileDownloadService
{
    public static async Task<HttpResponseMessage> DownloadAsync(HttpClient client, string remoteFileName, string outputPath, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/{Uri.EscapeDataString(remoteFileName)}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/x-ndjson"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return response;
        }

        try
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.Equals(mediaType, "application/x-ndjson", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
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
                    if (string.Equals(mediaType, "application/x-ndjson", StringComparison.OrdinalIgnoreCase))
                    {
                        var first = await ChunkedFileTransfer.ReceivePartsAsync(body, temp, long.MaxValue, cancellationToken);
                        ValidateFileName(first.FileName, remoteFileName);
                    }
                    else
                    {
                        StoredFileContentResponse? payload;
                        try
                        {
                            payload = await JsonSerializer.DeserializeAsync<StoredFileContentResponse>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken);
                        }
                        catch (JsonException ex)
                        {
                            throw new InvalidDataException("Invalid download response.", ex);
                        }
                        catch (ArgumentException ex)
                        {
                            throw new InvalidDataException("The JSON download is too large to read; the server must support chunked downloads.", ex);
                        }

                        if (payload is null || payload.ContentBase64 is null)
                        {
                            throw new InvalidDataException("Download response is missing file content.");
                        }
                        ValidateFileName(payload.FileName, remoteFileName);
                        byte[] bytes;
                        try
                        {
                            bytes = Convert.FromBase64String(payload.ContentBase64);
                        }
                        catch (FormatException ex)
                        {
                            throw new InvalidDataException("Invalid base64 in download response.", ex);
                        }
                        if (bytes.LongLength != payload.SizeInBytes)
                        {
                            throw new InvalidDataException("Download size does not match the response.");
                        }
                        await temp.WriteAsync(bytes, cancellationToken);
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

    private static void ValidateFileName(string fileName, string remoteFileName)
    {
        if (!string.Equals(fileName, Path.GetFileName(remoteFileName), StringComparison.Ordinal))
        {
            throw new InvalidDataException("Download response refers to a different file.");
    }
    }
}