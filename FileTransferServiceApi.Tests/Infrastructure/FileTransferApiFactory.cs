using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FileTransferServiceApi.Tests.Infrastructure;

public sealed class FileTransferApiFactory : WebApplicationFactory<Program>
{
    public FileTransferApiFactory(
        string storagePath,
        string sharedKey,
        bool enableIpBasedKeyEncryption = false,
        IEnumerable<string>? clientIpAddresses = null,
        bool overwrite = false,
        long? maxFileSizeBytes = null)
    {
        StoragePath = storagePath;
        SharedKey = sharedKey;
        EnableIpBasedKeyEncryption = enableIpBasedKeyEncryption;
        ClientIpAddresses = clientIpAddresses?.ToArray() ?? [];
        Overwrite = overwrite;
        MaxFileSizeBytes = maxFileSizeBytes;
    }

    public string StoragePath { get; }

    public string SharedKey { get; }

    public bool EnableIpBasedKeyEncryption { get; }

    public bool Overwrite { get; }

    public long? MaxFileSizeBytes { get; }

    public IReadOnlyList<string> ClientIpAddresses { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configurationBuilder) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["FileTransfer:Port"] = "5050",
                ["FileTransfer:SharedKey"] = SharedKey,
                ["FileTransfer:StoragePath"] = StoragePath,
                ["FileTransfer:Overwrite"] = Overwrite.ToString(),
                ["FileTransfer:EnableIpBasedKeyEncryption"] = EnableIpBasedKeyEncryption.ToString()
            };

            if (MaxFileSizeBytes.HasValue)
            {
                settings["FileTransfer:MaxFileSizeBytes"] = MaxFileSizeBytes.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            for (var i = 0; i < ClientIpAddresses.Count; i++)
            {
                settings[$"FileTransfer:ClientIpAddresses:{i}"] = ClientIpAddresses[i];
            }

            configurationBuilder.AddInMemoryCollection(settings);
        });
    }
}
