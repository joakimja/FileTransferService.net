using FileTransferServiceApi;
using FileTransferServiceApi.Models;
using FileTransferServiceApi.Options;
using FileTransferServiceApi.Presentation.CommandLine;
using FileTransferServiceApi.Services;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using System.Net.Http.Json;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

if (ClientCommand.TryParse(args, out var clientCommand, out var parseError))
{
    if (parseError is not null)
    {
        Console.Error.WriteLine(parseError);
        ClientCommand.WriteUsage();
        return;
    }

    await RunCommandAsync(clientCommand!);
    return;
}

var builder = WebApplication.CreateBuilder(args.Where(arg => !string.Equals(arg, "--overwrite", StringComparison.OrdinalIgnoreCase)).ToArray());

if (!ServerStartupArguments.TryParse(args, out var serverStartupArguments, out var serverStartupParseError))
{
    Console.Error.WriteLine(serverStartupParseError);
    ServerStartupArguments.WriteUsage();
    return;
}

if (serverStartupArguments.HasOverrides)
{
    builder.Configuration.AddInMemoryCollection(serverStartupArguments.ToConfigurationOverrides());
}

builder.Services.AddOptions<FileTransferOptions>()
    .Bind(builder.Configuration.GetSection(FileTransferOptions.SectionName))
    .Validate(options => options.MaxFileSizeBytes > 0, "FileTransfer:MaxFileSizeBytes must be greater than zero.")
    .ValidateOnStart();

builder.Services.Configure<JsonOptions>(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = null;
});

builder.Services.AddSingleton<IFileStorageService, FileStorageService>();
builder.Services.AddSingleton<IApiKeyProtectionService, ApiKeyProtectionService>();

var transferOptions = builder.Configuration
    .GetSection(FileTransferOptions.SectionName)
    .Get<FileTransferOptions>() ?? new FileTransferOptions();

builder.WebHost.UseUrls($"http://0.0.0.0:{transferOptions.Port}");

var app = builder.Build();

app.MapPost("/api/v1/files/size-check", (
    FileSizeCheckRequest request,
    HttpRequest httpRequest,
    IOptions<FileTransferOptions> options,
    IApiKeyProtectionService keyProtection,
    ILogger<Program> logger) =>
{
    var authorizationResult = AuthorizeRequest(httpRequest, options.Value, keyProtection, logger);
    if (authorizationResult is not null)
    {
        return authorizationResult;
    }

    if (request.SizeInBytes is null or < 0)
    {
        return Results.BadRequest(new { error = "SizeInBytes must be a non-negative integer." });
    }

    if (request.SizeInBytes > options.Value.MaxFileSizeBytes)
    {
        return FileTooLarge(options.Value.MaxFileSizeBytes);
    }

    return Results.Ok(new { MaxFileSizeBytes = options.Value.MaxFileSizeBytes });
});

app.MapPost("/api/v1/files/chunks", ReceiveChunkedFileAsync);

static async Task<IResult> ReceiveChunkedFileAsync(
    HttpRequest request,
    IOptions<FileTransferOptions> options,
    IFileStorageService storage,
    IApiKeyProtectionService keyProtection,
    ILogger<Program> logger,
    CancellationToken cancellationToken)
{
    var authorizationResult = AuthorizeRequest(request, options.Value, keyProtection, logger);
    if (authorizationResult is not null)
    {
        return authorizationResult;
    }

    if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
        !string.Equals(contentType.MediaType, "application/x-ndjson", StringComparison.OrdinalIgnoreCase))
    {
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    }

    var sizeFeature = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (sizeFeature is { IsReadOnly: false })
    {
        sizeFeature.MaxRequestBodySize = null;
    }

    try
    {
        var storedFile = await ChunkedFileTransfer.ReceiveAsync(request.Body, storage, options.Value.Overwrite, options.Value.MaxFileSizeBytes, cancellationToken);
        logger.LogInformation("Stored transferred file {FileName} at {Path}.", storedFile.FileName, storedFile.StoredPath);
        return Results.Ok(new FileTransferResponse(storedFile.FileName, storedFile.StoredPath, storedFile.SizeInBytes, DateTimeOffset.UtcNow));
    }
    catch (InvalidDataException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (FileSizeLimitExceededException)
    {
        return FileTooLarge(options.Value.MaxFileSizeBytes);
    }
}

app.MapGet("/health", (HttpContext httpContext, IOptions<FileTransferOptions> options) =>
{
    httpContext.Response.Headers.Append(
        "X-Ip-Key-Encryption-Enabled",
        options.Value.EnableIpBasedKeyEncryption.ToString());

    return Results.Ok(new { status = "ok" });
});

app.MapPost("/api/v1/files", async (
    HttpRequest httpRequest,
    IOptions<FileTransferOptions> options,
    IFileStorageService fileStorageService,
    IApiKeyProtectionService apiKeyProtectionService,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var authorizationResult = AuthorizeRequest(httpRequest, options.Value, apiKeyProtectionService, logger);

    if (authorizationResult is not null)
    {
        return authorizationResult;
    }

    if (System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(httpRequest.ContentType, out var mediaType) &&
        string.Equals(mediaType.MediaType, "application/x-ndjson", StringComparison.OrdinalIgnoreCase))
    {
        return await ReceiveChunkedFileAsync(httpRequest, options, fileStorageService, apiKeyProtectionService, logger, cancellationToken);
    }

    if (!httpRequest.HasJsonContentType())
    {
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    }

    FileTransferRequest? request;
    try
    {
        request = await httpRequest.ReadFromJsonAsync<FileTransferRequest>(cancellationToken);
    }
    catch (JsonException)
    {
        return Results.BadRequest();
    }

    if (request is null)
    {
        return Results.BadRequest();
    }

    if (string.IsNullOrWhiteSpace(request.FileName) || string.IsNullOrWhiteSpace(request.ContentBase64))
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [nameof(request.FileName)] = ["FileName is required."],
            [nameof(request.ContentBase64)] = ["ContentBase64 is required."]
        });
    }

    byte[] fileBytes;

    try
    {
        fileBytes = Convert.FromBase64String(request.ContentBase64);
    }
    catch (FormatException)
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [nameof(request.ContentBase64)] = ["ContentBase64 must be a valid base64 string."]
        });
    }

    if (fileBytes.LongLength > options.Value.MaxFileSizeBytes)
    {
        return FileTooLarge(options.Value.MaxFileSizeBytes);
    }

    var storedFile = await fileStorageService.SaveAsync(request.FileName, fileBytes, request.Overwrite || options.Value.Overwrite, cancellationToken);

    logger.LogInformation("Stored transferred file {FileName} at {Path}.", storedFile.FileName, storedFile.StoredPath);

    return Results.Ok(new FileTransferResponse(
        storedFile.FileName,
        storedFile.StoredPath,
        storedFile.SizeInBytes,
        DateTimeOffset.UtcNow));
});

app.MapGet("/api/v1/files", async (
    HttpRequest httpRequest,
    IOptions<FileTransferOptions> options,
    IFileStorageService fileStorageService,
    IApiKeyProtectionService apiKeyProtectionService,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var authorizationResult = AuthorizeRequest(httpRequest, options.Value, apiKeyProtectionService, logger);

    if (authorizationResult is not null)
    {
        return authorizationResult;
    }

    var storedFiles = await fileStorageService.ListAsync(cancellationToken);
    var response = storedFiles
        .Select(static file => new StoredFileDescriptor(file.FileName, file.SizeInBytes, file.LastModifiedUtc))
        .ToArray();

    return Results.Ok(response);
});

app.MapGet("/api/v1/files/{fileName}/chunks", async (
    string fileName,
    HttpRequest httpRequest,
    IOptions<FileTransferOptions> options,
    IFileStorageService fileStorageService,
    IApiKeyProtectionService apiKeyProtectionService,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var authorizationResult = AuthorizeRequest(httpRequest, options.Value, apiKeyProtectionService, logger);
    if (authorizationResult is not null)
    {
        return authorizationResult;
    }

    var storedFile = await fileStorageService.OpenReadAsync(fileName, cancellationToken);
    if (storedFile is null)
    {
        return Results.NotFound();
    }

    httpRequest.HttpContext.Response.RegisterForDisposeAsync(storedFile.Content);
    return Results.Stream(async output =>
    {
        using var content = ChunkedFileTransfer.CreateContent(storedFile.Content, storedFile.FileName);
        await content.CopyToAsync(output, cancellationToken);
    }, "application/x-ndjson");
});

app.MapGet("/api/v1/files/{fileName}", async (
    string fileName,
    HttpRequest httpRequest,
    IOptions<FileTransferOptions> options,
    IFileStorageService fileStorageService,
    IApiKeyProtectionService apiKeyProtectionService,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var authorizationResult = AuthorizeRequest(httpRequest, options.Value, apiKeyProtectionService, logger);

    if (authorizationResult is not null)
    {
        return authorizationResult;
    }

    var storedFile = await fileStorageService.OpenReadAsync(fileName, cancellationToken);

    if (storedFile is null)
    {
        return Results.NotFound();
    }

    var source = storedFile.Content;
    httpRequest.HttpContext.Response.Headers.Vary = "Accept";
    var accept = httpRequest.GetTypedHeaders().Accept;
    var chunkQuality = accept?.Where(static value => string.Equals(value.MediaType.Value, "application/x-ndjson", StringComparison.OrdinalIgnoreCase))
        .Select(static value => value.Quality.GetValueOrDefault(1)).DefaultIfEmpty(0).Max() ?? 0;
    var jsonQuality = accept?.Where(static value => string.Equals(value.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase))
        .Select(static value => value.Quality.GetValueOrDefault(1)).DefaultIfEmpty(0).Max() ?? 0;
    var acceptsJsonWildcard = accept?.Any(static value =>
        (value.MediaType.Value == "*/*" || value.MediaType.Value == "application/*") && value.Quality.GetValueOrDefault(1) > 0) == true;
    var useChunks = chunkQuality > 0 && chunkQuality >= jsonQuality &&
        (source.Length > ChunkedFileTransfer.RawPartBytes || (jsonQuality == 0 && !acceptsJsonWildcard));
    if (source.Length > ChunkedFileTransfer.RawPartBytes || useChunks)
    {
        httpRequest.HttpContext.Response.RegisterForDisposeAsync(source);
        if (useChunks)
        {
            return Results.Stream(async output =>
            {
                using var content = ChunkedFileTransfer.CreateContent(source, storedFile.FileName);
                await content.CopyToAsync(output, cancellationToken);
            }, "application/x-ndjson");
        }

        return Results.Stream(output => LegacyJsonDownload.WriteAsync(output, storedFile, cancellationToken), "application/json");
    }

    await using var ownedSource = source;
    var bytes = new byte[(int)source.Length];
    await source.ReadExactlyAsync(bytes, cancellationToken);
    return Results.Ok(new StoredFileContentResponse(storedFile.FileName, Convert.ToBase64String(bytes), bytes.LongLength, storedFile.LastModifiedUtc));
});

app.MapDelete("/api/v1/files/{fileName}", async (
    string fileName,
    HttpRequest httpRequest,
    IOptions<FileTransferOptions> options,
    IFileStorageService fileStorageService,
    IApiKeyProtectionService apiKeyProtectionService,
    ILogger<Program> logger,
    CancellationToken cancellationToken) =>
{
    var authorizationResult = AuthorizeRequest(httpRequest, options.Value, apiKeyProtectionService, logger);

    if (authorizationResult is not null)
    {
        return authorizationResult;
    }

    var deleted = await fileStorageService.DeleteAsync(fileName, cancellationToken);

    if (!deleted)
    {
        return Results.NotFound();
    }

    logger.LogInformation("Deleted transferred file {FileName}.", fileName);

    return Results.Ok(new DeleteFileResponse(fileName, true, DateTimeOffset.UtcNow));
});

app.Run();
return;

static async Task RunCommandAsync(ClientCommand clientCommand)
{
    using var httpClient = new HttpClient
    {
        BaseAddress = new Uri(clientCommand.TargetUrl, UriKind.Absolute),
        Timeout = clientCommand is SendFileCommand or GetFileCommand ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(100)
    };

    if (!await ConfigureAuthenticationAsync(httpClient, clientCommand.SharedKey))
    {
        return;
    }

    switch (clientCommand)
    {
        case SendFileCommand sendFileCommand:
            await RunSendAsync(httpClient, sendFileCommand);
            break;
        case ListFilesCommand:
            await RunListAsync(httpClient);
            break;
        case GetFileCommand getFileCommand:
            await RunGetAsync(httpClient, getFileCommand);
            break;
        case DeleteFileCommand deleteFileCommand:
            await RunDeleteAsync(httpClient, deleteFileCommand);
            break;
    }
}

static async Task RunSendAsync(HttpClient httpClient, SendFileCommand senderCommand)
{
    if (!File.Exists(senderCommand.FilePath))
    {
        Console.Error.WriteLine($"File not found: {senderCommand.FilePath}");
        Environment.ExitCode = 1;
        return;
    }

    try
    {
        await using var source = new FileStream(senderCommand.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        var fileName = Path.GetFileName(senderCommand.FilePath);
        using var response = await FileTransferSender.SendAsync(httpClient, source, fileName);
        await WriteResponseOrFailAsync(response, "Transfer completed successfully.", "Transfer failed");
    }
    catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Transfer failed: {ex.Message}");
        Environment.ExitCode = 1;
    }
}

static async Task RunListAsync(HttpClient httpClient)
{
    var response = await httpClient.GetAsync("/api/v1/files");

    if (!response.IsSuccessStatusCode)
    {
        await WriteFailureAsync(response, "List failed");
        return;
    }

    var files = await response.Content.ReadFromJsonAsync<StoredFileDescriptor[]>() ?? [];

    if (files.Length == 0)
    {
        Console.WriteLine("No files available.");
        return;
    }

    foreach (var file in files)
    {
        Console.WriteLine($"{file.FileName}\t{file.SizeInBytes}\t{file.LastModifiedUtc:O}");
    }
}

static async Task RunGetAsync(HttpClient httpClient, GetFileCommand getFileCommand)
{
    try
    {
        using var response = await FileDownloadService.DownloadAsync(httpClient, getFileCommand.RemoteFileName, getFileCommand.OutputPath);
        if (!response.IsSuccessStatusCode)
        {
            await WriteFailureAsync(response, "Download failed");
            return;
        }

        Console.WriteLine($"Downloaded {getFileCommand.RemoteFileName} to {Path.GetFullPath(getFileCommand.OutputPath)}");
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or TaskCanceledException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Download failed: {ex.Message}");
        Environment.ExitCode = 1;
    }
}

static async Task RunDeleteAsync(HttpClient httpClient, DeleteFileCommand deleteFileCommand)
{
    var response = await httpClient.DeleteAsync($"/api/v1/files/{Uri.EscapeDataString(deleteFileCommand.RemoteFileName)}");
    await WriteResponseOrFailAsync(response, "Delete completed successfully.", "Delete failed");
}

static async Task<bool> ConfigureAuthenticationAsync(HttpClient httpClient, string sharedKey)
{
    if (!await IsIpBasedEncryptionEnabledAsync(httpClient))
    {
        httpClient.DefaultRequestHeaders.Add("X-Api-Key", sharedKey);
        return true;
    }

    var clientIp = GetLocalIPv4Address();

    if (string.IsNullOrWhiteSpace(clientIp))
    {
        Console.Error.WriteLine("Could not determine a local IPv4 address for client-side IP-based key encryption.");
        Environment.ExitCode = 1;
        return false;
    }

    var apiKeyProtectionService = new ApiKeyProtectionService();
    var encryptedApiKey = apiKeyProtectionService.Protect(sharedKey, clientIp);
    httpClient.DefaultRequestHeaders.Add("X-Encrypted-Api-Key", encryptedApiKey);
    return true;
}

static async Task<bool> IsIpBasedEncryptionEnabledAsync(HttpClient httpClient)
{
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        using var response = await httpClient.GetAsync("/health", timeout.Token);

        if (!response.IsSuccessStatusCode)
        {
            return false;
        }

        if (!response.Headers.TryGetValues("X-Ip-Key-Encryption-Enabled", out var values))
        {
            return false;
        }

        return values.Any(value => bool.TryParse(value, out var enabled) && enabled);
    }
    catch
    {
        return false;
    }
}

static async Task WriteResponseOrFailAsync(
    HttpResponseMessage response,
    string successMessage,
    string failureMessage)
{
    if (!response.IsSuccessStatusCode)
    {
        await WriteFailureAsync(response, failureMessage);
        return;
    }

    Console.WriteLine(successMessage);
    Console.WriteLine(await response.Content.ReadAsStringAsync());
}

static async Task WriteFailureAsync(HttpResponseMessage response, string operationName)
{
    var responseText = await response.Content.ReadAsStringAsync();
    Console.Error.WriteLine($"{operationName} ({(int)response.StatusCode}): {responseText}");
    Environment.ExitCode = 1;
}

static IResult FileTooLarge(long maxFileSizeBytes) =>
    Results.Json(new { error = $"File exceeds the server limit of {maxFileSizeBytes} bytes.", MaxFileSizeBytes = maxFileSizeBytes },
        statusCode: StatusCodes.Status413PayloadTooLarge);

static IResult? AuthorizeRequest(
    HttpRequest httpRequest,
    FileTransferOptions configuredOptions,
    IApiKeyProtectionService apiKeyProtectionService,
    ILogger logger)
{
    var plainApiKey = httpRequest.Headers["X-Api-Key"].FirstOrDefault();
    var encryptedApiKey = httpRequest.Headers["X-Encrypted-Api-Key"].FirstOrDefault();

    if (string.IsNullOrWhiteSpace(configuredOptions.SharedKey))
    {
        logger.LogError("No shared key is configured for the API service.");
        return Results.Problem("API shared key is not configured.", statusCode: StatusCodes.Status500InternalServerError);
    }

    if (configuredOptions.EnableIpBasedKeyEncryption &&
        configuredOptions.AuthorizedClientIpAddresses.Count == 0)
    {
        logger.LogError("IP-based key encryption is enabled, but no client IP addresses are configured.");
        return Results.Problem("IP-based key encryption is enabled without configured client IP addresses.", statusCode: StatusCodes.Status500InternalServerError);
    }

    var isAuthorized = configuredOptions.EnableIpBasedKeyEncryption
        ? apiKeyProtectionService.TryMatchEncrypted(
            encryptedApiKey ?? string.Empty,
            configuredOptions.SharedKey,
            configuredOptions.AuthorizedClientIpAddresses)
        : string.Equals(plainApiKey, configuredOptions.SharedKey, StringComparison.Ordinal);

    if (!isAuthorized)
    {
        logger.LogWarning("Rejected incoming request because the API key did not match.");
        return Results.Unauthorized();
    }

    return null;
}

static string? GetLocalIPv4Address()
{
    foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
    {
        if (networkInterface.OperationalStatus != OperationalStatus.Up ||
            networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
        {
            continue;
        }

        var ipProperties = networkInterface.GetIPProperties();

        foreach (var unicastAddress in ipProperties.UnicastAddresses)
        {
            if (unicastAddress.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(unicastAddress.Address))
            {
                return unicastAddress.Address.ToString();
            }
        }
    }

    return null;
}

public partial class Program;
