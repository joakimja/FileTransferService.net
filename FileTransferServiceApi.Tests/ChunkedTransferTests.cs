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