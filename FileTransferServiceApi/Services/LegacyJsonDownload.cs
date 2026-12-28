using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FileTransferServiceApi.Services;

public static class LegacyJsonDownload
{
    public static async Task WriteAsync(Stream output, StoredFileStream file, CancellationToken cancellationToken)
    {
        var length = file.Content.Length;
        var prefix = $"{{\"FileName\":{JsonSerializer.Serialize(file.FileName)},\"ContentBase64\":\"";
        await output.WriteAsync(Encoding.UTF8.GetBytes(prefix), cancellationToken);

        var buffer = new byte[ChunkedFileTransfer.RawPartBytes];
        var remaining = length;
        while (remaining > 0)
        {
            var count = (int)Math.Min(buffer.Length, remaining);
            await file.Content.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken);
            var encoded = Convert.ToBase64String(buffer, 0, count);
            await output.WriteAsync(Encoding.ASCII.GetBytes(encoded), cancellationToken);
            remaining -= count;
        }

        if (await file.Content.ReadAsync(buffer.AsMemory(0, 1), cancellationToken) != 0)
        {
            throw new InvalidDataException("File changed during transfer.");
        }

        var suffix = $"\",\"SizeInBytes\":{length.ToString(CultureInfo.InvariantCulture)},\"LastModifiedUtc\":{JsonSerializer.Serialize(file.LastModifiedUtc)}}}";
        await output.WriteAsync(Encoding.UTF8.GetBytes(suffix), cancellationToken);
    }
}