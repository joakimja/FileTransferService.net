using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FileTransferServiceApi.Models;
using FileTransferServiceApi.Services;
using FileTransferServiceApi.Tests.Infrastructure;
using NUnit.Framework;

namespace FileTransferServiceApi.Tests;

[TestFixture]
public sealed class ChunkedTransferTests
{
    private string _storagePath = null!;
    private FileTransferApiFactory _factory = null!;

    [SetUp]
    public void SetUp()
    {
        _storagePath = Path.Combine(Path.GetTempPath(), $"chunk-tests-{Guid.NewGuid():N}");
        _factory = new FileTransferApiFactory(_storagePath, "test-key");
    }

    [TearDown]
    public void TearDown()
    {
        _factory.Dispose();
        if (Directory.Exists(_storagePath)) Directory.Delete(_storagePath, true);
    }

    [TestCase(0)]
    [TestCase(720000)]
    [TestCase(720001)]
    [TestCase(1440000)]
    [TestCase(1440001)]
    public async Task SenderAndReceiver_StoreExactBytes(int size)
    {
        var bytes = new byte[size];
        new Random(1234).NextBytes(bytes);
        using var source = new MemoryStream(bytes);
        using var client = AuthorizedClient();

        using var response = await FileTransferSender.SendAsync(client, source, "data.bin");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var result = await response.Content.ReadFromJsonAsync<FileTransferResponse>();
        Assert.That(result!.SizeInBytes, Is.EqualTo(size));
        Assert.That(await File.ReadAllBytesAsync(Path.Combine(_storagePath, "data.bin")), Is.EqualTo(bytes));
    }

    [Test]
    public async Task EncodedParts_AreUnderOneMillionBytesAndNumbered()
    {
        var bytes = new byte[ChunkedFileTransfer.RawPartBytes * 2 + 7];
        new Random(7).NextBytes(bytes);
        using var source = new MemoryStream(bytes);
        using var content = ChunkedFileTransfer.CreateContent(source, "data.bin");
        var data = await content.ReadAsByteArrayAsync();
        var lines = Encoding.UTF8.GetString(data).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines, Has.Length.EqualTo(3));
        var reconstructed = new List<byte>();
        for (var i = 0; i < lines.Length; i++)
        {
            Assert.That(Encoding.UTF8.GetByteCount(lines[i]) + 1, Is.LessThan(1_000_000));
            var part = JsonSerializer.Deserialize<FileTransferChunk>(lines[i])!;
            Assert.That(part.FileName, Is.EqualTo("data.bin"));
            Assert.That(part.TotalParts, Is.EqualTo(3));
            Assert.That(part.PartNumber, Is.EqualTo(i + 1));
            reconstructed.AddRange(Convert.FromBase64String(part.ContentBase64));
        }
        Assert.That(reconstructed, Is.EqualTo(bytes));
    }

    [TestCase("missing")]
    [TestCase("out-of-order")]
    [TestCase("duplicate")]
    [TestCase("inconsistent")]
    [TestCase("invalid-base64")]
    [TestCase("invalid-json")]
    [TestCase("no-newline")]
    [TestCase("extra")]
    [TestCase("oversized")]
    [TestCase("invalid-name")]
    public async Task InvalidTransfers_DoNotPublishOrOverwriteFile(string scenario)
    {
        Directory.CreateDirectory(_storagePath);
        var path = Path.Combine(_storagePath, "data.bin");
        await File.WriteAllTextAsync(path, "original");
        using var client = AuthorizedClient();
        var first = new FileTransferChunk("data.bin", 2, 1, "YQ==", true);
        var second = new FileTransferChunk("data.bin", 2, 2, "Yg==", true);
        var firstLine = JsonSerializer.Serialize(first) + "\n";
        var secondLine = JsonSerializer.Serialize(second) + "\n";
        var body = scenario switch
        {
            "missing" => firstLine,
            "out-of-order" => secondLine + firstLine,
            "duplicate" => firstLine + firstLine,
            "inconsistent" => firstLine + JsonSerializer.Serialize(second with { FileName = "other.bin" }) + "\n",
            "invalid-base64" => firstLine + JsonSerializer.Serialize(second with { ContentBase64 = "!" }) + "\n",
            "invalid-json" => firstLine + "{bad}\n",
            "no-newline" => firstLine + secondLine.TrimEnd('\n'),
            "extra" => firstLine + secondLine + secondLine,
            "oversized" => new string('a', 1_000_000) + "\n",
            "invalid-name" => JsonSerializer.Serialize(first with { FileName = ".." }) + "\n" + secondLine,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        using var content = new StringContent(body, Encoding.UTF8, "application/x-ndjson");

        using var response = await client.PostAsync("/api/v1/files/chunks", content);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("original"));
        Assert.That(Directory.GetFiles(_storagePath), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task ChunkedTransfer_RespectsOverwriteAndAuthentication()
    {
        Directory.CreateDirectory(_storagePath);
        await File.WriteAllTextAsync(Path.Combine(_storagePath, "data.bin"), "original");
        var part = new FileTransferChunk("data.bin", 1, 1, "bmV3");
        using var unauthorized = _factory.CreateClient();
        using var rejected = await unauthorized.PostAsync("/api/v1/files/chunks", JsonLines(part));
        Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using var client = AuthorizedClient();
        using var renamed = await client.PostAsync("/api/v1/files/chunks", JsonLines(part));
        Assert.That(renamed.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_storagePath, "data_1.bin")), Is.EqualTo("new"));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_storagePath, "data.bin")), Is.EqualTo("original"));

        using var overwritten = await client.PostAsync("/api/v1/files/chunks", JsonLines(part with { Overwrite = true }));
        Assert.That(overwritten.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_storagePath, "data.bin")), Is.EqualTo("new"));
    }

    [Test]
    public async Task ChunkedTransfer_ServerOverwriteOption_ReplacesExistingFile()
    {
        _factory.Dispose();
        _factory = new FileTransferApiFactory(_storagePath, "test-key", overwrite: true);
        Directory.CreateDirectory(_storagePath);
        var path = Path.Combine(_storagePath, "data.bin");
        await File.WriteAllTextAsync(path, "original");
        using var client = AuthorizedClient();
        using var response = await client.PostAsync("/api/v1/files/chunks", JsonLines(new FileTransferChunk("data.bin", 1, 1, "bmV3")));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("new"));
        Assert.That(Directory.GetFiles(_storagePath), Has.Length.EqualTo(1));
    }

    [TestCase(0)]
    [TestCase(42)]
    [TestCase(1440001)]
    public async Task Download_ReceivesAllPartsAndReplacesOutput(int size)
    {
        _factory.Dispose();
        _factory = new FileTransferApiFactory(_storagePath, "test-key", maxFileSizeBytes: 1);
        Directory.CreateDirectory(_storagePath);
        var bytes = new byte[size];
        new Random(42).NextBytes(bytes);
        await File.WriteAllBytesAsync(Path.Combine(_storagePath, "data.bin"), bytes);
        var output = Path.Combine(_storagePath, "output.bin");
        await File.WriteAllTextAsync(output, "old");
        using var client = AuthorizedClient();

        using var response = await FileDownloadService.DownloadAsync(client, "data.bin", output);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await File.ReadAllBytesAsync(output), Is.EqualTo(bytes));
        Assert.That(Directory.GetFiles(_storagePath, ".file-transfer-*.tmp"), Is.Empty);
    }

    [Test]
    public async Task Download_RequiresAuthorizationAndReturnsNotFound()
    {
        using var unauthorized = _factory.CreateClient();
        using var rejected = await unauthorized.GetAsync("/api/v1/files/data.bin/chunks");
        Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        using var client = AuthorizedClient();
        using var missing = await client.GetAsync("/api/v1/files/data.bin/chunks");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Download_AcceptsEncryptedKey()
    {
        _factory.Dispose();
        _factory = new FileTransferApiFactory(_storagePath, "test-key", enableIpBasedKeyEncryption: true, clientIpAddresses: ["10.0.0.1"]);
        Directory.CreateDirectory(_storagePath);
        await File.WriteAllTextAsync(Path.Combine(_storagePath, "data.bin"), "secured");
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Encrypted-Api-Key", new ApiKeyProtectionService().Protect("test-key", "10.0.0.1"));

        using var response = await FileDownloadService.DownloadAsync(client, "data.bin", Path.Combine(_storagePath, "output.bin"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_storagePath, "output.bin")), Is.EqualTo("secured"));
    }

    [TestCase("missing")]
    [TestCase("bad-base64")]
    [TestCase("wrong-name")]
    [TestCase("content-type")]
    public async Task Download_InvalidResponsePreservesExistingOutput(string scenario)
    {
        Directory.CreateDirectory(_storagePath);
        var output = Path.Combine(_storagePath, "output.bin");
        await File.WriteAllTextAsync(output, "original");
        var part = scenario switch
        {
            "missing" => new FileTransferChunk("data.bin", 2, 1, "YQ=="),
            "bad-base64" => new FileTransferChunk("data.bin", 1, 1, "!"),
            "wrong-name" => new FileTransferChunk("other.bin", 1, 1, "YQ=="),
            _ => new FileTransferChunk("data.bin", 1, 1, "YQ==")
        };
        using var client = new HttpClient(new DownloadHandler(JsonSerializer.Serialize(part) + "\n", scenario == "content-type" ? "application/json" : "application/x-ndjson"))
        {
            BaseAddress = new Uri("http://localhost")
        };

        Assert.ThrowsAsync<InvalidDataException>(async () => await FileDownloadService.DownloadAsync(client, "data.bin", output));
        Assert.That(await File.ReadAllTextAsync(output), Is.EqualTo("original"));
        Assert.That(Directory.GetFiles(_storagePath, ".file-transfer-*.tmp"), Is.Empty);
    }

    [Test]
    public async Task LegacyDownload_RejectsLargeFilesWithoutSerializing()
    {
        Directory.CreateDirectory(_storagePath);
        await using (var file = File.Create(Path.Combine(_storagePath, "large.bin")))
        {
            file.SetLength(90_000_001);
        }
        using var client = AuthorizedClient();
        using var response = await client.GetAsync("/api/v1/files/large.bin");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("chunked download endpoint"));
    }

    private sealed class DownloadHandler(string body, string contentType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, contentType) });
    }

    private HttpClient AuthorizedClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "test-key");
        return client;
    }

    private static HttpContent JsonLines(FileTransferChunk part)
    {
        var content = new StringContent(JsonSerializer.Serialize(part) + "\n", Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-ndjson");
        return content;
    }
}