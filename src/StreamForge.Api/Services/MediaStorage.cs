using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using StreamForge.Contracts;

namespace StreamForge.Api.Services;

// Episode 2: creators upload straight to Blob Storage with a short-lived SAS URL.
// The file never passes through our API, so a 2 GB upload costs our servers nothing.
public class MediaStorage
{
    private readonly BlobServiceClient _blobs;
    private readonly string? _browserBase;   // Codespaces: "/blob" (the web app relays to Azurite)

    public MediaStorage(IConfiguration config)
    {
        _browserBase = config["Storage:BrowserBaseUrl"];
        var url = config["Storage:BlobUrl"];
        _blobs = string.IsNullOrEmpty(url)
            ? new BlobServiceClient(config.GetConnectionString("Storage"))             // Azurite locally
            : new BlobServiceClient(new Uri(url), new DefaultAzureCredential());      // managed identity in Azure
    }

    /// <summary>Base URL viewers stream from, e.g. https://stxxx.blob.core.windows.net/media</summary>
    public string MediaBaseUrl => _blobs.GetBlobContainerClient(Containers.Media).Uri.ToString();

    public async Task EnsureContainersAsync()
    {
        await _blobs.GetBlobContainerClient(Containers.Uploads).CreateIfNotExistsAsync();
        // Azurite only: in Azure the Bicep template creates "media" with blob-level public read.
        if (_blobs.CanGenerateAccountSasUri)
        {
            await _blobs.GetBlobContainerClient(Containers.Media).CreateIfNotExistsAsync(PublicAccessType.Blob);
            // The browser PUTs uploads and fetches captions cross-origin, so Blob needs CORS (Bicep does this in Azure).
            var props = (await _blobs.GetPropertiesAsync()).Value;
            props.Cors = [new BlobCorsRule { AllowedOrigins = "*", AllowedMethods = "GET,HEAD,PUT,OPTIONS",
                                             AllowedHeaders = "*", ExposedHeaders = "*", MaxAgeInSeconds = 3600 }];
            await _blobs.SetPropertiesAsync(props);
        }
    }

    public static string SourceBlobName(string videoId) => $"{videoId}/source";

    public async Task<UploadTicket> CreateUploadTicketAsync(string videoId)
    {
        var blob = _blobs.GetBlobContainerClient(Containers.Uploads).GetBlobClient(SourceBlobName(videoId));
        var expires = DateTimeOffset.UtcNow.AddMinutes(30);
        var sas = new BlobSasBuilder(BlobSasPermissions.Create | BlobSasPermissions.Write, expires)
        {
            BlobContainerName = Containers.Uploads,
            BlobName = blob.Name,
            Resource = "b",
            StartsOn = DateTimeOffset.UtcNow.AddMinutes(-5)   // clock skew
        };

        Uri uri;
        if (blob.CanGenerateSasUri)
            uri = blob.GenerateSasUri(sas);                   // Azurite: signed with the account key
        else
        {
            // Azure: no account keys anywhere. A user delegation key comes from our managed identity
            // (it needs the "Storage Blob Delegator" + "Storage Blob Data Contributor" roles).
            var key = await _blobs.GetUserDelegationKeyAsync(new BlobGetUserDelegationKeyOptions(expires));
            uri = new BlobUriBuilder(blob.Uri) { Sas = sas.ToSasQueryParameters(key.Value, _blobs.AccountName) }.ToUri();
        }
        var url = uri.ToString();
        if (!string.IsNullOrEmpty(_browserBase)) url = url.Replace(_blobs.Uri.ToString().TrimEnd('/'), _browserBase.TrimEnd('/'));
        return new UploadTicket(videoId, url, expires);
    }

    public async Task<bool> SourceExistsAsync(string videoId) =>
        await _blobs.GetBlobContainerClient(Containers.Uploads).GetBlobClient(SourceBlobName(videoId)).ExistsAsync();
}
