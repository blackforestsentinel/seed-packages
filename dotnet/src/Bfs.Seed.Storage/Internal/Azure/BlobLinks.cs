using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using Bfs.Seed.Storage;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Signed links to blobs: with the account key if the client has one, otherwise with a user delegation key.</summary>
internal sealed class BlobLinks(SeedStorageClients clients)
{
    private static readonly TimeSpan MinKeyLifetime = TimeSpan.FromHours(24);

    private readonly DelegationKeys fileKeys = new(
        async (start, expiry, token) => (await clients.Blobs.GetUserDelegationKeyAsync(new BlobGetUserDelegationKeyOptions(expiry) { StartsOn = start }, token)).Value,
        TimeProvider.System);

    private readonly SemaphoreSlim gate = new(1);
    private UserDelegationKey? key;

    public Task<Uri> CreateAsync(
        string container, string name, BlobSasPermissions permissions, DateTimeOffset expiresAt, string? contentType, string? contentDisposition,
        CancellationToken cancellationToken) =>
        SignAsync(container, name, permissions, expiresAt, contentType, contentDisposition, () => GetKeyAsync(expiresAt, cancellationToken), cancellationToken);

    /// <summary>
    /// F-37, F-38: a link that answers with the blob's own headers. Its keys are apart from those of the other links, whose key
    /// is replaced whenever a link needs a longer one.
    /// </summary>
    public Task<Uri> CreateForFileAsync(string container, string name, DateTimeOffset expiresAt, DateTimeOffset? windowStart, CancellationToken cancellationToken) =>
        SignAsync(container, name, BlobSasPermissions.Read, expiresAt, null, null, () => fileKeys.GetAsync(windowStart, expiresAt, cancellationToken), cancellationToken);

    private async Task<Uri> SignAsync(
        string container, string name, BlobSasPermissions permissions, DateTimeOffset expiresAt, string? contentType, string? contentDisposition,
        Func<Task<UserDelegationKey>> getKey, CancellationToken cancellationToken)
    {
        var blob = (await clients.GetContainerAsync(container, cancellationToken)).GetBlobClient(name);

        // Without a start time: a clock ahead of the service would make the link fail at first.
        var sas = new BlobSasBuilder(permissions, expiresAt)
        {
            BlobContainerName = container,
            BlobName = name,
            Resource = "b",
            ContentType = contentType,
            ContentDisposition = contentDisposition,
            Protocol = blob.Uri.Scheme == Uri.UriSchemeHttps ? SasProtocol.Https : SasProtocol.HttpsAndHttp,
        };
        return blob.CanGenerateSasUri
            ? blob.GenerateSasUri(sas)
            : blob.GenerateUserDelegationSasUri(sas, await getKey());
    }

    /// <summary>A key signs many links. It has to live as long as the link and may live up to 7 days.</summary>
    private async Task<UserDelegationKey> GetKeyAsync(DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (key is null || key.SignedExpiresOn < expiresAt)
            {
                var earliest = DateTimeOffset.UtcNow + MinKeyLifetime;
                var options = new BlobGetUserDelegationKeyOptions(expiresAt > earliest ? expiresAt : earliest);
                key = (await clients.Blobs.GetUserDelegationKeyAsync(options, cancellationToken)).Value;
            }

            return key;
        }
        finally
        {
            gate.Release();
        }
    }
}
