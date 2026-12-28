namespace FileTransferServiceApi.Models;

public sealed record FileTransferChunk(string FileName, int TotalParts, int PartNumber, string ContentBase64, bool Overwrite = false);