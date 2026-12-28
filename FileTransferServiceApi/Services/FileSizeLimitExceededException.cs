namespace FileTransferServiceApi.Services;

public sealed class FileSizeLimitExceededException(long maxFileSizeBytes)
    : Exception($"File exceeds the server limit of {maxFileSizeBytes} bytes.");