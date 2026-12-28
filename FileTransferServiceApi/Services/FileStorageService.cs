using FileTransferServiceApi.Options;
using Microsoft.Extensions.Options;

namespace FileTransferServiceApi.Services;

public interface IFileStorageService
{
    Task<StoredFileResult> SaveAsync(string incomingFileName, byte[] content, bool overwrite, CancellationToken cancellationToken);

    Task<StoredFileResult> SaveAsync(string incomingFileName, Stream content, bool overwrite, CancellationToken cancellationToken);

    Task<IReadOnlyList<StoredFileEntry>> ListAsync(CancellationToken cancellationToken);

    Task<StoredFileContent?> GetAsync(string fileName, CancellationToken cancellationToken);

    Task<StoredFileStream?> OpenReadAsync(string fileName, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(string fileName, CancellationToken cancellationToken);
}

public sealed class FileStorageService(IOptions<FileTransferOptions> options) : IFileStorageService
{
    public async Task<StoredFileResult> SaveAsync(string incomingFileName, Stream content, bool overwrite, CancellationToken cancellationToken)
    {
        var sanitizedFileName = Path.GetFileName(incomingFileName);
        if (string.IsNullOrWhiteSpace(sanitizedFileName) || sanitizedFileName is "." or "..")
        {
            throw new InvalidOperationException("Incoming file name is invalid.");
        }

        var storageRoot = EnsureStorageRoot();
        var stagingDirectory = Path.Combine(storageRoot, ".transfers");
        Directory.CreateDirectory(stagingDirectory);
        var stagingPath = Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            long length;
            await using (var staging = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                await content.CopyToAsync(staging, cancellationToken);
                length = staging.Length;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var targetPath = overwrite
                ? Path.Combine(storageRoot, sanitizedFileName)
                : GetUniquePath(storageRoot, sanitizedFileName);
            File.Move(stagingPath, targetPath, overwrite);
            return new StoredFileResult(Path.GetFileName(targetPath), targetPath, length);
        }
        finally
        {
            File.Delete(stagingPath);
        }
    }

    public async Task<StoredFileResult> SaveAsync(string incomingFileName, byte[] content, bool overwrite, CancellationToken cancellationToken)
    {
        var sanitizedFileName = Path.GetFileName(incomingFileName);

        if (string.IsNullOrWhiteSpace(sanitizedFileName))
        {
            throw new InvalidOperationException("Incoming file name is invalid.");
        }

        var storageRoot = Path.GetFullPath(options.Value.StoragePath);
        Directory.CreateDirectory(storageRoot);

        var targetPath = overwrite
            ? Path.Combine(storageRoot, sanitizedFileName)
            : GetUniquePath(storageRoot, sanitizedFileName);
        await File.WriteAllBytesAsync(targetPath, content, cancellationToken);

        return new StoredFileResult(Path.GetFileName(targetPath), targetPath, content.LongLength);
    }

    public Task<IReadOnlyList<StoredFileEntry>> ListAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var storageRoot = EnsureStorageRoot();
        var files = Directory
            .EnumerateFiles(storageRoot)
            .Select(path =>
            {
                var fileInfo = new FileInfo(path);
                return new StoredFileEntry(
                    fileInfo.Name,
                    fileInfo.Length,
                    new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero));
            })
            .OrderBy(static file => file.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return Task.FromResult<IReadOnlyList<StoredFileEntry>>(files);
    }

    public Task<StoredFileStream?> OpenReadAsync(string fileName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = TryResolveExistingFilePath(fileName);
        if (fullPath is null)
        {
            return Task.FromResult<StoredFileStream?>(null);
        }

        try
        {
            var fileInfo = new FileInfo(fullPath);
            var lastModifiedUtc = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
            var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            return Task.FromResult<StoredFileStream?>(new StoredFileStream(fileInfo.Name, stream, lastModifiedUtc));
        }
        catch (FileNotFoundException)
        {
            return Task.FromResult<StoredFileStream?>(null);
        }
    }

    public async Task<StoredFileContent?> GetAsync(string fileName, CancellationToken cancellationToken)
    {
        var fullPath = TryResolveExistingFilePath(fileName);

        if (fullPath is null)
        {
            return null;
        }

        var fileInfo = new FileInfo(fullPath);
        var content = await File.ReadAllBytesAsync(fullPath, cancellationToken);

        return new StoredFileContent(
            fileInfo.Name,
            fullPath,
            content,
            fileInfo.Length,
            new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero));
    }

    public Task<bool> DeleteAsync(string fileName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var fullPath = TryResolveExistingFilePath(fileName);

        if (fullPath is null)
        {
            return Task.FromResult(false);
        }

        File.Delete(fullPath);
        return Task.FromResult(true);
    }

    private string EnsureStorageRoot()
    {
        var storageRoot = Path.GetFullPath(options.Value.StoragePath);
        Directory.CreateDirectory(storageRoot);
        return storageRoot;
    }

    private static string GetUniquePath(string storageRoot, string sanitizedFileName)
    {
        var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(sanitizedFileName);
        var extension = Path.GetExtension(sanitizedFileName);
        var candidatePath = Path.Combine(storageRoot, sanitizedFileName);
        var counter = 1;

        while (File.Exists(candidatePath))
        {
            candidatePath = Path.Combine(storageRoot, $"{fileNameWithoutExtension}_{counter}{extension}");
            counter++;
        }

        return candidatePath;
    }

    private string? TryResolveExistingFilePath(string incomingFileName)
    {
        var sanitizedFileName = Path.GetFileName(incomingFileName);

        if (string.IsNullOrWhiteSpace(sanitizedFileName))
        {
            return null;
        }

        var storageRoot = EnsureStorageRoot();
        var fullPath = Path.GetFullPath(Path.Combine(storageRoot, sanitizedFileName));

        if (!fullPath.StartsWith(storageRoot, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(fullPath))
        {
            return null;
        }

        return fullPath;
    }
}

public sealed record StoredFileResult(string FileName, string StoredPath, long SizeInBytes);

public sealed record StoredFileEntry(string FileName, long SizeInBytes, DateTimeOffset LastModifiedUtc);

public sealed record StoredFileStream(string FileName, Stream Content, DateTimeOffset LastModifiedUtc);

public sealed record StoredFileContent(
    string FileName,
    string StoredPath,
    byte[] Content,
    long SizeInBytes,
    DateTimeOffset LastModifiedUtc);
