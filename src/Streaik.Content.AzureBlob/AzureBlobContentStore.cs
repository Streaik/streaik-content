using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Streaik.Content.AzureBlob;

/// <param name="content">A private container reserved for Streaik content.</param>
/// <param name="legacyConversations">A different, existing private AIHappey conversations container, if enabled.</param>
public sealed class AzureBlobContentStore(BlobContainerClient content, BlobContainerClient? legacyConversations = null)
    : IContentStore, ILegacyConversationAttachments
{
    public async Task<StorePage> ListAsync(ContentOwner owner, ContentKind kind, int pageSize, string? continuation,
        CancellationToken ct)
    {
        var (container, prefix, _) = Scope(owner, kind);
        await foreach (var page in container.GetBlobsByHierarchyAsync(BlobTraits.Metadata, BlobStates.None, delimiter: "/",
            prefix: prefix, cancellationToken: ct).AsPages(continuation, pageSize))
        {
            var items = new List<ContentEntry>();
            foreach (var item in page.Values)
            {
                if (!item.IsBlob || !item.Blob.Name.StartsWith(prefix, StringComparison.Ordinal)
                    || !item.Blob.Name.EndsWith(".json", StringComparison.Ordinal)) continue;
                var id = item.Blob.Name[prefix.Length..^5];
                if (!ContentIds.IsValid(kind, id) || item.Blob.Properties.ETag is not { } etag) continue;
                items.Add(Entry(id, etag, item.Blob.Properties.LastModified, item.Blob.Metadata));
            }

            // Azure can return an empty NextMarker on the final page.
            var next = page.ContinuationToken;
            return new StorePage(items, string.IsNullOrEmpty(next) ? null : next);
        }
        return new StorePage([], null);
    }

    public async Task<StoredContent?> ReadAsync(ContentOwner owner, ContentKind kind, string id, CancellationToken ct)
    {
        var (container, prefix, _) = Scope(owner, kind);
        var blob = Document(container, prefix, kind, id);
        try
        {
            var data = (await blob.DownloadContentAsync(ct)).Value;
            return new StoredContent(Entry(id, data.Details.ETag, data.Details.LastModified, data.Details.Metadata),
                data.Content.ToMemory());
        }
        catch (RequestFailedException ex) when (IsMissing(ex)) { return null; }
    }

    public async Task<ContentEntry?> GetEntryAsync(ContentOwner owner, ContentKind kind, string id, CancellationToken ct)
    {
        var (container, prefix, _) = Scope(owner, kind);
        var blob = Document(container, prefix, kind, id);
        try
        {
            var properties = (await blob.GetPropertiesAsync(cancellationToken: ct)).Value;
            return Entry(id, properties.ETag, properties.LastModified, properties.Metadata);
        }
        catch (RequestFailedException ex) when (IsMissing(ex)) { return null; }
    }

    public async Task<StoreWrite> WriteAsync(ContentOwner owner, ContentKind kind, string id, ReadOnlyMemory<byte> json,
        IReadOnlyDictionary<string, string> metadata, string? expectedETag, CancellationToken ct)
    {
        var (container, prefix, _) = Scope(owner, kind);
        var blob = Document(container, prefix, kind, id);
        var options = new BlobUploadOptions
        {
            Metadata = new Dictionary<string, string>(metadata),
            HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
            Conditions = expectedETag is null
                ? new BlobRequestConditions { IfNoneMatch = ETag.All }
                : new BlobRequestConditions { IfMatch = new ETag(expectedETag) }
        };
        try
        {
            var result = (await blob.UploadAsync(new BinaryData(json), options, ct)).Value;
            return new StoreWrite(WriteStatus.Written, result.ETag.ToString());
        }
        catch (RequestFailedException ex) when (expectedETag is not null && IsMissing(ex))
        { return new StoreWrite(WriteStatus.Missing); }
        catch (RequestFailedException ex) when (IsConditionFailure(ex))
        { return new StoreWrite(WriteStatus.PreconditionFailed); }
    }

    public async Task<WriteStatus> DeleteAsync(ContentOwner owner, ContentKind kind, string id, string expectedETag,
        CancellationToken ct)
    {
        var (container, prefix, isLegacy) = Scope(owner, kind);
        var blob = Document(container, prefix, kind, id);
        try
        {
            await blob.DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots,
                conditions: new BlobRequestConditions { IfMatch = new ETag(expectedETag) }, cancellationToken: ct);
        }
        catch (RequestFailedException ex) when (IsMissing(ex)) { return WriteStatus.Missing; }
        catch (RequestFailedException ex) when (IsConditionFailure(ex)) { return WriteStatus.PreconditionFailed; }

        // V1 creates no new sidecars. A replacement/recreation cannot depend on these bytes.
        if (isLegacy)
        {
            var attachmentPrefix = AttachmentPrefix(prefix, id);
            await foreach (var item in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix: attachmentPrefix, cancellationToken: ct))
                await container.DeleteBlobIfExistsAsync(item.Name, DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: ct);
        }
        return WriteStatus.Written;
    }

    public async Task<byte[]?> ReadAsync(ContentOwner owner, string conversationId, string sha256, CancellationToken ct)
    {
        var (container, prefix, isLegacy) = Scope(owner, ContentKind.Conversations);
        if (!isLegacy || !ContentIds.IsValid(ContentKind.Conversations, conversationId)
            || sha256.Length != 64 || !sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) return null;

        try
        {
            var blob = container.GetBlobClient(AttachmentPrefix(prefix, conversationId) + sha256);
            return (await blob.DownloadContentAsync(ct)).Value.Content.ToArray();
        }
        catch (RequestFailedException ex) when (IsMissing(ex)) { return null; }
    }

    private (BlobContainerClient Container, string Prefix, bool IsLegacy) Scope(ContentOwner owner, ContentKind kind)
    {
        if (kind == ContentKind.Conversations && owner.LegacyObjectId is { } oid)
            return (legacyConversations ?? throw new InvalidOperationException("No legacy conversation container is configured."),
                $"{oid:D}/", true);

        return (content, $"{kind.Path()}/{owner.Key}/", false);
    }

    private static BlobClient Document(BlobContainerClient container, string prefix, ContentKind kind, string id)
    {
        if (!ContentIds.IsValid(kind, id)) throw new ArgumentException("Invalid document ID.", nameof(id));
        return container.GetBlobClient($"{prefix}{id}.json");
    }

    private static string AttachmentPrefix(string prefix, string id) => $"{prefix}{id}/attachments/";

    private static ContentEntry Entry(string id, ETag etag, DateTimeOffset? modified, IDictionary<string, string>? metadata) =>
        new(id, etag.ToString(), modified ?? DateTimeOffset.MinValue,
            metadata is null ? new Dictionary<string, string>() : new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase));

    private static bool IsMissing(RequestFailedException ex) => ex.Status == 404 && ex.ErrorCode == "BlobNotFound";
    private static bool IsConditionFailure(RequestFailedException ex) => ex.Status == 412
        || (ex.Status == 409 && ex.ErrorCode == "BlobAlreadyExists");
}
