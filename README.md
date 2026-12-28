# FileTransferService.net
 
Self-hosted file transfer in .NET for sending files between two computers without FTP, Samba, or external third-party dependencies.

The application is built around two roles:

- an API service that exposes the file transfer endpoints
- a client that can upload, list, download, and delete files by talking to that API

The API listens on the configured HTTP port. The client reads local files, converts them to base64 for upload, and can later list, download, and acknowledge files through the same API. Both sides use the same shared key to authorize the operations.

## Documentation

Full documentation is available here:

- [Operations and configuration guide](./docs/filetransferservice-guide.md)

## Quick Start

1. Configure the API in `FileTransferServiceApi/appsettings.json`.
2. Use the same key in the client when connecting to the API.
3. Start the API.
4. Send a file from the other computer.
5. Use `list` to inspect available files, `get` to download them, and `delete` to acknowledge and remove them from the API queue.

## Target Frameworks

The solution can be built for both .NET 8 LTS and .NET 10:

```cmd
dotnet build FileTransferServiceApi.sln -f net8.0
dotnet build FileTransferServiceApi.sln -f net10.0
```

Publish a Windows executable for the runtime you want to deploy:

```cmd
dotnet publish FileTransferServiceApi\FileTransferServiceApi.csproj -c Release -f net8.0 -r win-x64 --self-contained false
dotnet publish FileTransferServiceApi\FileTransferServiceApi.csproj -c Release -f net10.0 -r win-x64 --self-contained false
```

Publish self-contained Windows executables when the target computer should not need a separately installed .NET runtime:

```cmd
dotnet publish FileTransferServiceApi\FileTransferServiceApi.csproj -c Release -f net8.0 -r win-x64 --self-contained true --ignore-failed-sources -o FileTransferServiceApi\Releases\win-x64-selfcontained-net8
dotnet publish FileTransferServiceApi\FileTransferServiceApi.csproj -c Release -f net10.0 -r win-x64 --self-contained true --ignore-failed-sources -o FileTransferServiceApi\Releases\win-x64-selfcontained-net10
```

Use `net8.0` when you want the LTS target. Use `net10.0` when the target computer has the .NET 10 runtime installed.

## Example Configuration

```json
{
  "FileTransfer": {
    "Port": 5050,
    "SharedKey": "my-secret-key",
    "StoragePath": "ReceivedFiles",
    "MaxFileSizeBytes": 100000000,
    "EnableIpBasedKeyEncryption": false,
    "ClientIpAddresses": []
  }
}
```

## Start API

Example for a normal user in `cmd.exe` with a published application:

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe
```

You can override the API port, receive folder, and password when starting the API:

```cmd
FileTransferServiceApi.exe --port 8080 --folder C:\FileTransfer\Inbox --password my-secret-key
```

`--folder` is the receive folder used by the API. `--storage-path` is also accepted as an alias.
`--password` sets the shared key used by the API. `--key` is also accepted as an alias.

Start the API with `--overwrite` to replace existing files with the same name on every upload:

```cmd
FileTransferServiceApi.exe --port 8080 --folder C:\FileTransfer\Inbox --password my-secret-key --overwrite
```

## Send File

For API uploads, include `"Overwrite": true` in the JSON body to replace an existing file with the same name. If omitted or `false`, the upload is saved with a numbered suffix instead. See the [operations guide](docs/filetransferservice-guide.md) for the request format.

The client automatically streams large files as numbered JSON parts, each smaller than 1,000,000 bytes. The receiving API publishes the file only after all parts arrive in order. Both client and API must support the chunked endpoint for these transfers.

The server accepts files up to 100,000,000 bytes (100 MB) by default. Set `FileTransfer:MaxFileSizeBytes` in the server's `appsettings.json` to a positive number of bytes to change the limit. The client checks the file size with the server before uploading; an oversized file is rejected without sending its contents. Update both client and server to versions supporting the size-check endpoint.

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe send --file C:\temp\example.txt --url http://api-host:5050 --key my-secret-key
```

If you want to use IP-based key encryption, use the same command:

```cmd
FileTransferServiceApi.exe send --file C:\temp\example.txt --url http://api-host:5050 --key my-secret-key
```

The client automatically detects a local IPv4 address when IP-based key encryption is enabled.

## List Files

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe list --url http://api-host:5050 --key my-secret-key
```

## Download File

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe get --file example.txt --url http://api-host:5050 --key my-secret-key --output C:\temp\example.txt
```

If `--output` is provided, the file is saved exactly at that path on the client.

If `--output` is omitted, the file is saved in the current working directory using the remote file name.

The client uses the same file URL for small and large downloads. For large files, updated clients negotiate numbered parts; the output is published only after every part arrives. The destination directory needs space for a temporary copy. Existing callers continue to receive the original JSON format by default, but their own JSON parsers may impose limits on large base64 strings. Both client and server must support the negotiated format for large chunked transfers.

## Delete File After Verification

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe delete --file example.txt --url http://api-host:5050 --key my-secret-key
```
