using System.Net;
using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using FileTransferServiceApi.Models;

namespace FileTransferServiceApi.Services;

public static class ChunkedFileTransfer
{
    public const int MaxPartBytes = 1_000_000;
    public const int RawPartBytes = 720_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions ChunkSerializationOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static HttpContent CreateContent(Stream source, string fileName)
        => new ChunkContent(source, fileName);

    public static async Task<StoredFileResult> ReceiveAsync(Stream body, IFileStorageService storage, bool serverOverwrite, long maxFileSizeBytes, CancellationToken cancellationToken)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"file-transfer-{Guid.NewGuid():N}.tmp");
        await using var temp = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var first = await ReceivePartsAsync(body, temp, maxFileSizeBytes, cancellationToken);
        temp.Position = 0;
        return await storage.SaveAsync(first.FileName, temp, first.Overwrite || serverOverwrite, cancellationToken);
    }

    public static async Task<FileTransferChunk> ReceivePartsAsync(Stream body, Stream destination, long maxFileSizeBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        using var line = new MemoryStream();
        FileTransferChunk? first = null;
        long expectedPart = 1;
        long receivedBytes = 0;

        while (true)
        {
            var read = await body.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            var start = 0;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] != (byte)'\n')
                {
                    continue;
                }

                if (line.Length + i - start + 1 >= MaxPartBytes)
                {
                    throw new InvalidDataException("Each JSON part must be smaller than 1 MB.");
                }

                line.Write(buffer, start, i - start);
                FileTransferChunk? part;
                try
                {
                    part = JsonSerializer.Deserialize<FileTransferChunk>(line.GetBuffer().AsSpan(0, (int)line.Length), JsonOptions);
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException("Invalid JSON part.", ex);
                }

                if (part is null || !IsValidFileName(part.FileName) || part.TotalParts < 1 ||
                    part.PartNumber != expectedPart || part.PartNumber > part.TotalParts || part.ContentBase64 is null ||
                    (first is not null && (part.FileName != first.FileName || part.TotalParts != first.TotalParts || part.Overwrite != first.Overwrite)))
                {
                    throw new InvalidDataException("Invalid, missing, out-of-order, or inconsistent file part.");
                }

                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(part.ContentBase64);
                }
                catch (FormatException ex)
                {
                    throw new InvalidDataException("Invalid base64 in file part.", ex);
                }

                if (bytes.LongLength > maxFileSizeBytes - receivedBytes)
                {
                    throw new FileSizeLimitExceededException(maxFileSizeBytes);
                }

                await destination.WriteAsync(bytes, cancellationToken);
                receivedBytes += bytes.LongLength;
                first ??= part;
                expectedPart++;
                line.SetLength(0);
                start = i + 1;
            }

            if (line.Length + read - start + 1 >= MaxPartBytes)
            {
                throw new InvalidDataException("Each JSON part must be smaller than 1 MB.");
            }

            line.Write(buffer, start, read - start);
        }

        if (line.Length != 0 || first is null || expectedPart - 1 != first.TotalParts)
        {
            throw new InvalidDataException("Transfer ended before all file parts were received.");
        }

        return first;
    }

    private static bool IsValidFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return false;
        }

        var name = Path.GetFileName(fileName);
        return !string.IsNullOrWhiteSpace(name) && name is not "." and not ".." &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    private sealed class ChunkContent : HttpContent
    {
        private readonly Stream _source;
        private readonly string _fileName;

        public ChunkContent(Stream source, string fileName)
        {
            _source = source;
            _fileName = fileName;
            Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var length = _source.Length - _source.Position;
            var totalPartsLong = Math.Max(1, length / RawPartBytes + (length % RawPartBytes == 0 ? 0 : 1));
            if (totalPartsLong > int.MaxValue)
            {
                throw new InvalidDataException("File has too many parts.");
            }

            var totalParts = (int)totalPartsLong;
            var buffer = new byte[RawPartBytes];
            for (long number = 1; number <= totalParts; number++)
            {
                var bytesToRead = (int)Math.Min(RawPartBytes, length);
                await _source.ReadExactlyAsync(buffer.AsMemory(0, bytesToRead), cancellationToken);
                length -= bytesToRead;
                var part = new FileTransferChunk(_fileName, totalParts, (int)number, Convert.ToBase64String(buffer, 0, bytesToRead));
                var json = JsonSerializer.SerializeToUtf8Bytes(part, ChunkSerializationOptions);
                if (json.Length + 1 >= MaxPartBytes)
                {
                    throw new InvalidDataException("JSON part exceeds the size limit.");
                }

                await stream.WriteAsync(json, cancellationToken);
                await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
            }
            if (await _source.ReadAsync(buffer.AsMemory(0, 1), cancellationToken) != 0)
            {
                throw new InvalidDataException("File changed during transfer.");
            }
        }
    }
}