# Operations and Configuration Guide

## Overview

The solution is built around two roles:

- an API service that exposes the file transfer endpoints
- a client that talks to the API for upload, list, download, and delete operations

The API runs as a self-hosted HTTP service on the configured port. The client runs the same program in command mode and calls the API endpoints for each operation.

Uploaded files are sent as base64 in JSON format to the API.

## How the Flow Works

There are two common flows in the service.

### Scenario 1: Send a File to the API

1. The API starts and listens on the configured port.
2. The client reads a local file from disk.
3. The client sends the file size to `/api/v1/files/size-check`. If the server rejects it, the client does not send file contents.
4. The client sends file bytes as base64 to `/api/v1/files`. Files larger than 720,000 bytes and empty files are streamed in numbered parts.
5. The client includes a shared key in the HTTP header `X-Api-Key`.
6. The API compares the key with its local configuration.
7. If the key matches, the base64 payload is decoded into bytes.
8. For chunked uploads the API checks every part, then saves the file only after the complete request has arrived.
9. The API responds with information about the file that was received.

### Scenario 2: List, Download, and Confirm Files

1. The API starts and listens on the configured port.
2. The client calls the API to get the list of files currently available in the storage folder.
3. The client sends an HTTP `GET` request to `/api/v1/files`.
4. The client includes the shared key in the request header.
5. The API validates the key and responds with information about the files in the folder.
6. The client selects a file and downloads it with `GET /api/v1/files/{fileName}`.
7. The API returns the original JSON format for small files and streams large files in numbered JSON parts when the client requests that format.
8. The client verifies the file locally after download.
9. When the file has been successfully verified, the client confirms it by sending `DELETE /api/v1/files/{fileName}`.
10. The API removes the file from the folder so it is no longer returned by `list`.

## API

### Health Check

Used to verify that the service is running.

```http
GET /health
```

Response:

```json
{
  "status": "ok"
}
```

### Receive File

The built-in sender checks the server limit before uploading. The server also checks actual decoded file size on both upload endpoints, including when callers bypass the preliminary check. Files over the configured limit return `413 Payload Too Large` and are not saved.

```http
POST /api/v1/files
X-Api-Key: <shared-key>
Content-Type: application/json
```

Request body:

```json
{
  "FileName": "example.txt",
  "ContentBase64": "SGVsbG8gd29ybGQ="
}
```

Set `"Overwrite": true` in the request body to replace an existing file with the same name. When omitted or `false`, a numbered suffix is added instead. The response's `FileName` contains the name actually stored.

### Receive a Chunked File

```http
POST /api/v1/files
X-Api-Key: <shared-key>
Content-Type: application/x-ndjson
```

The request body is a stream of UTF-8 JSON objects, one per line, including a newline after the final object. Each JSON line including its newline must be strictly smaller than 1,000,000 bytes. For example:

```text
{"FileName":"example.txt","TotalParts":2,"PartNumber":1,"ContentBase64":"SGVsbG8g","Overwrite":false}
{"FileName":"example.txt","TotalParts":2,"PartNumber":2,"ContentBase64":"d29ybGQ=","Overwrite":false}
```

`PartNumber` starts at 1 and must increase consecutively through `TotalParts`. The file name, total and overwrite flag must match on every part. Each `ContentBase64` is decoded separately and the decoded bytes are concatenated in order. The client uses 720,000 raw bytes per full part, so only the last part needs base64 padding. The API returns `200 OK` with the normal file response only after it has received exactly all parts and saved the file. Missing, duplicate, out-of-order, oversized, inconsistent or invalid parts fail without publishing or overwriting a file.

The parts form **one HTTP request**, not independently retryable uploads. An interrupted request must be restarted from the beginning. Temporary disk space is needed both in the system temporary directory and in the storage directory; incomplete files are not listed. Ensure any reverse proxy permits the overall request size and duration. The built-in client and receiving API must both support NDJSON on the original URL. Older callers can continue to send the existing single-JSON request. The `/api/v1/files/chunks` URL from version 1.0.8 remains available for compatibility.

### Check File Size Before Upload

```http
POST /api/v1/files/size-check
X-Api-Key: <shared-key>
Content-Type: application/json
```

```json
{ "SizeInBytes": 123456 }
```

The size is the number of original file bytes, not the base64 length. A non-negative size at or below the server limit returns `200 OK` with `MaxFileSizeBytes`; a larger size returns `413 Payload Too Large` with the limit. This preliminary check does not reserve space or replace enforcement during the upload. Clients must stop if the check fails. New clients require a server that supports this endpoint; older clients can still use the existing upload endpoints but may send data before the limit is rejected.

### List Available Files

```http
GET /api/v1/files
X-Api-Key: <shared-key>
```

Response:

```json
[
  {
    "FileName": "example.txt",
    "SizeInBytes": 11,
    "LastModifiedUtc": "2026-04-13T10:15:30+00:00"
  }
]
```

### Download a File

The built-in client uses the same authenticated URL for all downloads and requests support for both formats:

```http
GET /api/v1/files/example.txt
X-Api-Key: <shared-key>
Accept: application/x-ndjson, application/json
```

For files over 720,000 bytes the response is `application/x-ndjson`, with the same numbered part format and size limits described under Receive a Chunked File. Smaller files and empty files use the original JSON response shown below. All parts must arrive in order and the stream must finish successfully. The client writes to a temporary file in the destination directory and replaces the destination only after validation. Allow enough disk space and configure proxies for the response size and duration. Interrupted downloads must be restarted; the protocol does not include a checksum.

The upload limit `MaxFileSizeBytes` does not restrict downloads of already stored files. Without an explicit NDJSON `Accept` header, the server returns the original JSON response for all sizes, streaming its base64 value for large files. Existing clients do not need a new URL, but may still be unable to parse very large JSON strings due to their own parser or memory limits. Updated clients and servers are needed to use the chunked format on this URL. The `/api/v1/files/{fileName}/chunks` URL from version 1.0.8 remains available for compatibility.

Legacy endpoint:

```http
GET /api/v1/files/example.txt
X-Api-Key: <shared-key>
```

Response:

```json
{
  "FileName": "example.txt",
  "ContentBase64": "SGVsbG8gd29ybGQ=",
  "SizeInBytes": 11,
  "LastModifiedUtc": "2026-04-13T10:15:30+00:00"
}
```

### Delete a File After Verification

```http
DELETE /api/v1/files/example.txt
X-Api-Key: <shared-key>
```

Response:

```json
{
  "FileName": "example.txt",
  "Deleted": true,
  "DeletedAtUtc": "2026-04-13T10:20:00+00:00"
}
```

## What to Configure

All core configuration is stored in:

- `FileTransferServiceApi/appsettings.json`

The section that controls the feature is:

```json
{
  "FileTransfer": {
    "Port": 5050,
    "SharedKey": "change-this-key",
    "StoragePath": "ReceivedFiles",
    "MaxFileSizeBytes": 100000000,
    "EnableIpBasedKeyEncryption": false,
    "ClientIpAddresses": []
  }
}
```

### `Port`

The port the API should listen on.

Examples:

- `5050`
- `8080`
- `9000`

This must also be the port the client calls in its `--url`.

### `SharedKey`

The shared secret key used to authorize the transfer.

Important:

- the same key must be used on both sides
- if the key does not match, the API returns `401 Unauthorized`
- always replace the default value before using the solution in production

Example:

```json
"SharedKey": "my-secret-key-2026"
```

### `StoragePath`

The directory where the API stores incoming files.

It can be:

- a relative path, for example `ReceivedFiles`
- an absolute path, for example `C:\\FileTransfer\\Inbox`

Example:

```json
"StoragePath": "C:\\FileTransfer\\Inbox"
```

If the directory does not exist, it is created automatically.

If a file with the same name already exists, the next file is saved with a suffix, for example:

- `report.txt`
- `report_1.txt`
- `report_2.txt`

### `MaxFileSizeBytes`

Maximum decoded file size in bytes, inclusive. The default is `100000000` bytes (100 MB). Set a positive integer in the server configuration, for example `"MaxFileSizeBytes": 250000000` for 250 MB, and restart the server. Zero and negative values are invalid. Large transfers also require sufficient temporary and storage disk space; this per-file limit does not limit aggregate disk usage or concurrent transfers.

### `EnableIpBasedKeyEncryption`

Enables an optional mode where the client does not transmit the shared key in plain text, but instead sends an IP-based encrypted variant in the `X-Encrypted-Api-Key` header.

Example:

```json
"EnableIpBasedKeyEncryption": true
```

When this mode is enabled, the client automatically detects a local IPv4 address on the computer where the program is running and uses it to encrypt the key.

### `ClientIpAddresses`

List of client IP addresses the API is allowed to try when decrypting the key.

Example:

```json
"ClientIpAddresses": [
  "192.168.1.20",
  "192.168.1.21"
]
```

The API iterates through the list until a valid decryption is found.

## Build and Publish

The application multi-targets .NET 8 LTS and .NET 10. Build the target you want explicitly:

```cmd
dotnet build FileTransferServiceApi.sln -f net8.0
dotnet build FileTransferServiceApi.sln -f net10.0
```

Publish a Windows executable for the runtime installed on the target computer:

```cmd
dotnet publish FileTransferServiceApi\FileTransferServiceApi.csproj -c Release -f net8.0 -r win-x64 --self-contained false
dotnet publish FileTransferServiceApi\FileTransferServiceApi.csproj -c Release -f net10.0 -r win-x64 --self-contained false
```

Publish self-contained Windows executables when the target computer should not need a separately installed .NET runtime:

```cmd
dotnet publish FileTransferServiceApi\FileTransferServiceApi.csproj -c Release -f net8.0 -r win-x64 --self-contained true --ignore-failed-sources -o FileTransferServiceApi\Releases\win-x64-selfcontained-net8
dotnet publish FileTransferServiceApi\FileTransferServiceApi.csproj -c Release -f net10.0 -r win-x64 --self-contained true --ignore-failed-sources -o FileTransferServiceApi\Releases\win-x64-selfcontained-net10
```

Use the `net8.0` build for the LTS runtime, for example when you want the broadest Windows 10 and Windows 11 deployment target. Use the `net10.0` build when the target computer has the .NET 10 runtime installed.

## Configuration for the API Service

On the computer that will host the API, you should:

1. Place the published application files in a folder on the computer.
2. Update `appsettings.json`.
3. Choose a port.
4. Choose a storage folder.
5. Set a strong shared key.
6. Open the firewall for the selected port if the computer must be reachable from the network.
7. Start the application as a process or service.

Example:

```json
{
  "FileTransfer": {
    "Port": 5050,
    "SharedKey": "super-secret-key",
    "StoragePath": "C:\\FileTransfer\\Inbox",
    "EnableIpBasedKeyEncryption": true,
    "ClientIpAddresses": [
      "192.168.1.20",
      "192.168.1.21"
    ]
  }
}
```

Start:

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe
```

You can also override the API port, storage folder, and password at startup without editing `appsettings.json`:

```cmd
FileTransferServiceApi.exe --port 8080 --folder C:\FileTransfer\Inbox --password super-secret-key
```

Startup arguments:

- `--port`: port the API should listen on, for example `8080`
- `--folder`: directory where incoming files are stored
- `--storage-path`: alias for `--folder`
- `--password`: shared key used by the API
- `--key`: alias for `--password`
- `--overwrite`: replace an existing file with the same name on every upload. Without this flag, a numbered suffix is used unless the request specifies `Overwrite: true`.

Then verify that the API responds:

```cmd
curl http://localhost:5050/health
```

## Configuration for the Client

On the computer that will act as a client, you do not need to host the API unless you want that machine to expose the service too. You do need to know:

- the API address or IP
- the API port
- the same shared key used by the API
- the path to the file to send

The same shared key and optional IP-based key encryption are also required when listing, downloading, and deleting files from the API.

Example:

- API: `http://192.168.1.50:5050`
- key: `super-secret-key`
- file: `C:\Temp\report.pdf`

## Send a File

Example command:

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe send --file C:\Temp\report.pdf --url http://192.168.1.50:5050 --key super-secret-key
```

With IP-based key encryption enabled in `appsettings.json`:

```cmd
FileTransferServiceApi.exe send --file C:\Temp\report.pdf --url http://192.168.1.50:5050 --key super-secret-key
```

Parameters:

- `send`: starts the program in client upload mode
- `--file`: local path to the file to send
- `--url`: API base URL including port
- `--key`: shared key that must match the API configuration

When IP-based key encryption is enabled, the program tries to find an active local IPv4 address automatically. That address must be included in the API's `ClientIpAddresses`. The legacy config name `SenderIpAddresses` is still accepted for backward compatibility.

## List Available Files

Example command:

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe list --url http://192.168.1.50:5050 --key super-secret-key
```

This command is the first step on the client side when you want to see what is currently waiting in the API queue.

The command returns one row per file in this format:

```text
<FileName><tab><SizeInBytes><tab><LastModifiedUtc>
```

Example output:

```text
report.pdf	24576	2026-04-13T10:15:30.0000000+00:00
invoice.xml	982	2026-04-13T10:18:04.0000000+00:00
```

Use the exact file name from the first column when you later run `get` or `delete`.

If the queue is empty, the client prints:

```text
No files available.
```

## Download a File

Example command:

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe get --file report.pdf --url http://192.168.1.50:5050 --key super-secret-key --output C:\Temp\report.pdf
```

Parameters:

- `get`: starts download mode
- `--file`: remote file name to fetch from the API
- `--url`: API base URL including port
- `--key`: shared key that must match the API configuration
- `--output`: optional local output path; if omitted, the remote file name is used in the current directory

Where the file is stored on the client:

- if `--output` is provided, the file is written exactly to that path
- if `--output` is omitted, the file is written in the current working directory using the remote file name

Examples:

```cmd
FileTransferServiceApi.exe get --file report.pdf --url http://192.168.1.50:5050 --key super-secret-key --output C:\Temp\report.pdf
```

This stores the file at:

```text
C:\Temp\report.pdf
```

```cmd
FileTransferServiceApi.exe get --file report.pdf --url http://192.168.1.50:5050 --key super-secret-key
```

If this command is run from `C:\Tools\FileTransfer`, the file is stored at:

```text
C:\Tools\FileTransfer\report.pdf
```

What happens during `get`:

1. The client calls `GET /api/v1/files/{fileName}` on the API.
2. The service returns the original JSON for small files or streams numbered JSON parts for large files.
3. The client creates the local output directory if it does not already exist.
4. The client validates all parts and replaces the output with the completed temporary file.
5. The file remains in the API storage until you explicitly confirm it with `delete`.

Example output:

```text
Downloaded report.pdf to C:\Temp\report.pdf
```

Recommended use:

- use `get` to copy the file to a local working folder
- verify the file content, size, or downstream processing
- only remove it from the service after the verification is complete

## Delete a File After Successful Validation

Example command:

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe delete --file report.pdf --url http://192.168.1.50:5050 --key super-secret-key
```

Parameters:

- `delete`: removes a previously transferred file from the API
- `--file`: remote file name to delete after verification
- `--url`: API base URL including port
- `--key`: shared key that must match the API configuration

This command is the acknowledgement step. In operational terms, "confirming" a file means that you have successfully downloaded and validated it and can now remove it from the API queue.

Example output:

```text
Delete completed successfully.
{"FileName":"report.pdf","Deleted":true,"DeletedAtUtc":"2026-04-13T10:20:00+00:00"}
```

Important:

- `delete` permanently removes the file from the service storage folder
- if you call `delete` before running `get`, the file will no longer be available for download
- if the file was already removed earlier, the service returns `404 Not Found`

## Recommended Client Workflow

When you work as a client against the API, the normal sequence is:

1. Run `list` to see which files are available.
2. Run `get` for the file you want to process.
3. Validate the downloaded file locally.
4. Run `delete` to acknowledge the file and remove it from the service.

Example session:

```cmd
cd C:\FileTransferService
FileTransferServiceApi.exe list --url http://192.168.1.50:5050 --key super-secret-key
FileTransferServiceApi.exe get --file report.pdf --url http://192.168.1.50:5050 --key super-secret-key --output C:\Temp\report.pdf
FileTransferServiceApi.exe delete --file report.pdf --url http://192.168.1.50:5050 --key super-secret-key
```

This gives you a predictable inbox-style flow:

- `list` shows what is waiting
- `get` copies the file out of the service
- `delete` confirms that the file has been handled

## Example Deployment Setups

### Example 1: Two Computers on the Same Network

- Computer B runs the service on `http://192.168.1.50:5050`
- Computer A sends files to that address
- The same `SharedKey` is used on both sides

### Example 2: API Running as a Windows Service

The application is self-hosted and can run in the background as a service through standard Windows service registration or a wrapper for the published executable.

What matters for functionality is:

- that the process runs continuously
- that the correct `appsettings.json` is used
- that the firewall allows the selected port

## Error Handling

### `401 Unauthorized`

Cause:

- wrong key in `X-Api-Key`
- the client uses a different key than the API

Action:

- verify that `SharedKey` is identical on both sides
- verify that the correct IP is included in `ClientIpAddresses`

### `404 Not Found`

Cause:

- the requested file does not exist in the API storage
- the file has already been deleted after a previous acknowledgement

Action:

- run `list` again to confirm the current file name
- verify that the file has not already been confirmed and deleted

### `400 Bad Request`

Cause:

- `FileName` is missing
- `ContentBase64` is missing
- the base64 string is invalid

Action:

- verify that the client sends a complete payload

### `500 Internal Server Error`

Cause:

- the API has invalid configuration
- `SharedKey` is empty in the API configuration
- write access fails for the storage folder

Action:

- check `appsettings.json`
- check file system permissions for `StoragePath`

### `413 Payload Too Large`

The file exceeds `FileTransfer:MaxFileSizeBytes`, or an HTTP server or proxy has its own request-size limit. Reduce the file size or adjust the appropriate server-side limit.

## Security Recommendations

- Use a strong and long `SharedKey`.
- Always replace the default value before deployment.
- Open only the port that is required.
- Prefer running the service on an internal network or behind additional network protection.
- Give the service account write access only to the directory that is required.
- Treat IP-based key encryption as an extra layer of protection, not as a replacement for HTTPS/TLS.

## Files in the Project

The most important files for the functionality are:

- `FileTransferServiceApi/Program.cs`
- `FileTransferServiceApi/Presentation/CommandLine/SenderCommand.cs` containing the `ClientCommand` model
- `FileTransferServiceApi/Services/FileStorageService.cs`
- `FileTransferServiceApi/appsettings.json`

## Tests

The project includes NUnit tests that verify:

- file upload works with the correct key
- an incorrect key is rejected
- command-line arguments for client command mode are parsed correctly

Test project:

- `FileTransferServiceApi.Tests`

