using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FileTransferServiceApi.Models;
using FileTransferServiceApi.Options;
using FileTransferServiceApi.Services;
using FileTransferServiceApi.Tests.Infrastructure;
using NUnit.Framework;

namespace FileTransferServiceApi.Tests;

[TestFixture]
public sealed class FileSizeLimitTests
{
    private string _storagePath = null!;
    private FileTransferApiFactory _factory = null!;

    [SetUp]
    public void SetUp()
    {
        _storagePath = Path.Combine(Path.GetTempPath(), $"size-limit-tests-{Guid.NewGuid():N}");
        _factory = new FileTransferApiFactory(_storagePath, "test-key");
    }

    [TearDown]
    public void TearDown()
    {
        _factory.Dispose();
        if (Directory.Exists(_storagePath)) Directory.Delete(_storagePath, true);
    }

    [TestCase(100_000_000, HttpStatusCode.OK)]
    [TestCase(100_000_001, HttpStatusCode.RequestEntityTooLarge)]
    [TestCase(0, HttpStatusCode.OK)]
    [TestCase(-1, HttpStatusCode.BadRequest)]
    public async Task SizeCheck_DefaultLimit_EnforcesBoundary(long size, HttpStatusCode expected)
    {
        using var client = AuthorizedClient();
        using var response = await client.PostAsJsonAsync("/api/v1/files/size-check", new FileSizeCheckRequest(size));
        Assert.That(new FileTransferOptions().MaxFileSizeBytes, Is.EqualTo(100_000_000));
        Assert.That(response.StatusCode, Is.EqualTo(expected));
        Assert.That(Directory.Exists(_storagePath), Is.False);
    }

    [Test]
    public async Task Sender_WhenSizeCheckIsUnsupported_DoesNotUpload()
    {
        using var handler = new UnsupportedSizeCheckHandler();
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        using var source = new MemoryStream(new byte[] { 1, 2, 3 });
        using var response = await FileTransferSender.SendAsync(client, source, "data.bin");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(handler.RequestCount, Is.EqualTo(1));
        Assert.That(handler.RequestPath, Is.EqualTo("/api/v1/files/size-check"));
        Assert.That(source.Position, Is.Zero);
    }

    [Test]
    public async Task SizeCheck_RequiresSizeAndAuthentication()
    {
        using var unauthorized = _factory.CreateClient();
        using var rejected = await unauthorized.PostAsJsonAsync("/api/v1/files/size-check", new FileSizeCheckRequest(1));
        Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using var client = AuthorizedClient();
        using var missing = await client.PostAsJsonAsync("/api/v1/files/size-check", new { });
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task SizeCheck_ConfiguredHigherLimit_ReplacesDefault()
    {
        SetLimit(150_000_000);
        using var client = AuthorizedClient();
        using var allowed = await client.PostAsJsonAsync("/api/v1/files/size-check", new FileSizeCheckRequest(150_000_000));
        using var rejected = await client.PostAsJsonAsync("/api/v1/files/size-check", new FileSizeCheckRequest(150_000_001));
        Assert.That(allowed.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await allowed.Content.ReadAsStringAsync(), Does.Contain("150000000"));
        Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
    }

    [Test]
    public async Task SizeCheck_AcceptsEncryptedKey()
    {
        _factory.Dispose();
        _factory = new FileTransferApiFactory(_storagePath, "test-key", enableIpBasedKeyEncryption: true, clientIpAddresses: ["10.0.0.1"]);
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Encrypted-Api-Key", new ApiKeyProtectionService().Protect("test-key", "10.0.0.1"));
        using var response = await client.PostAsJsonAsync("/api/v1/files/size-check", new FileSizeCheckRequest(1));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task ConfiguredLimit_RejectsBeforeReadingOrUploadingFile()
    {
        SetLimit(3);
        using var client = AuthorizedClient();
        using var source = new MemoryStream(new byte[] { 1, 2, 3, 4 });
        using var response = await FileTransferSender.SendAsync(client, source, "large.bin");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("3 bytes"));
        Assert.That(source.Position, Is.Zero);
        Assert.That(Directory.Exists(_storagePath), Is.False);
    }

    [Test]
    public async Task ConfiguredLimit_AllowsFileAtBoundary()
    {
        SetLimit(3);
        using var client = AuthorizedClient();
        using var source = new MemoryStream(new byte[] { 1, 2, 3 });
        using var response = await FileTransferSender.SendAsync(client, source, "data.bin");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(_storagePath, "data.bin")), Is.EqualTo(new byte[] { 1, 2, 3 }));
    }

    [Test]
    public async Task ExistingEndpoint_EnforcesConfiguredLimitWithoutPreflight()
    {
        SetLimit(3);
        using var client = AuthorizedClient();
        using var response = await client.PostAsJsonAsync("/api/v1/files", new FileTransferRequest("large.bin", Convert.ToBase64String(new byte[4])));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        Assert.That(Directory.Exists(_storagePath), Is.False);
    }

    [Test]
    public async Task ChunkedEndpoint_EnforcesActualSizeDespiteEarlierApproval()
    {
        SetLimit(3);
        Directory.CreateDirectory(_storagePath);
        var path = Path.Combine(_storagePath, "data.bin");
        await File.WriteAllTextAsync(path, "original");
        using var client = AuthorizedClient();
        using var approval = await client.PostAsJsonAsync("/api/v1/files/size-check", new FileSizeCheckRequest(3));
        Assert.That(approval.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var part1 = new FileTransferChunk("data.bin", 2, 1, Convert.ToBase64String(new byte[3]), true);
        var part2 = new FileTransferChunk("data.bin", 2, 2, Convert.ToBase64String(new byte[1]), true);
        using var content = new StringContent(JsonSerializer.Serialize(part1) + "\n" + JsonSerializer.Serialize(part2) + "\n", Encoding.UTF8, "application/x-ndjson");
        using var response = await client.PostAsync("/api/v1/files/chunks", content);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("original"));
        Assert.That(Directory.GetFiles(_storagePath), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task ChunkedEndpoint_AllowsFileAtConfiguredBoundary()
    {
        SetLimit(3);
        using var client = AuthorizedClient();
        using var content = new StringContent(JsonSerializer.Serialize(new FileTransferChunk("data.bin", 1, 1, "AQID")) + "\n", Encoding.UTF8, "application/x-ndjson");
        using var response = await client.PostAsync("/api/v1/files/chunks", content);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(_storagePath, "data.bin")), Is.EqualTo(new byte[] { 1, 2, 3 }));
    }

    private void SetLimit(long limit)
    {
        _factory.Dispose();
        _factory = new FileTransferApiFactory(_storagePath, "test-key", maxFileSizeBytes: limit);
    }

    private HttpClient AuthorizedClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "test-key");
        return client;
    }

    private sealed class UnsupportedSizeCheckHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? RequestPath { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            RequestPath = request.RequestUri?.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}