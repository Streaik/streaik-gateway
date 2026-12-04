using System.Runtime.CompilerServices;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Streaik.Providers;
using Streaik.Providers.Azure;

namespace Streaik.Gateway.AzureAuth;

internal sealed class AzureBlobSkillStore(BlobContainerClient container) : IAzureSkillStore
{
    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var entries = container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            bool next;
            try { next = await entries.MoveNextAsync(); }
            catch (Exception ex) when (IsStorageFailure(ex)) { throw StorageFailure(); }
            if (!next) yield break;
            yield return entries.Current.Name;
        }
    }

    public async Task<AzureSkillObject?> ReadAsync(string key, int maxBytes, CancellationToken ct)
    {
        try
        {
            var reply = await container.GetBlobClient(key).DownloadStreamingAsync(cancellationToken: ct);
            await using var source = reply.Value.Content;
            if (reply.Value.Details.ContentLength > maxBytes) throw StorageFailure();
            using var buffer = new MemoryStream();
            var chunk = new byte[65536];
            while (await source.ReadAsync(chunk, ct) is > 0 and var read)
            {
                if (buffer.Length + read > maxBytes) throw StorageFailure();
                buffer.Write(chunk, 0, read);
            }
            return new(buffer.ToArray(), reply.Value.Details.ETag.ToString());
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.BlobNotFound.ToString()) { return null; }
        catch (Exception ex) when (IsStorageFailure(ex)) { throw StorageFailure(); }
    }

    public async Task<bool> TryWriteAsync(string key, byte[] bytes, string? etag, CancellationToken ct)
    {
        try
        {
            await container.GetBlobClient(key).UploadAsync(BinaryData.FromBytes(bytes), new BlobUploadOptions
            {
                Conditions = etag is null ? new() { IfNoneMatch = ETag.All } : new() { IfMatch = new ETag(etag) },
                HttpHeaders = new() { ContentType = key.EndsWith(".zip", StringComparison.Ordinal) ? "application/zip" : "application/json" }
            }, ct);
            return true;
        }
        catch (RequestFailedException ex) when (IsConflict(ex)) { return false; }
        catch (Exception ex) when (IsStorageFailure(ex)) { throw StorageFailure(); }
    }

    public async Task<bool> TryDeleteAsync(string key, string? etag, CancellationToken ct)
    {
        try
        {
            var result = await container.GetBlobClient(key).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots,
                etag is null ? null : new() { IfMatch = new ETag(etag) }, ct);
            return result.Value;
        }
        catch (RequestFailedException ex) when (IsConflict(ex)) { return false; }
        catch (Exception ex) when (IsStorageFailure(ex)) { throw StorageFailure(); }
    }

    private static bool IsConflict(RequestFailedException ex) => ex.Status == 412
        || ex.ErrorCode is "BlobAlreadyExists" or "BlobNotFound";

    private static bool IsStorageFailure(Exception ex) => ex is RequestFailedException or AuthenticationFailedException or HttpRequestException or IOException;
    private static ProviderRequestException StorageFailure() => new("Azure skill storage is unavailable or returned invalid data.", 502);
}
