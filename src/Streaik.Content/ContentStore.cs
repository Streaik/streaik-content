namespace Streaik.Content;

public enum ContentKind { Conversations, Transcriptions, Images, Videos, Speech }

public static class ContentKinds
{
    public static string Path(this ContentKind kind) => kind switch
    {
        ContentKind.Conversations => "conversations",
        ContentKind.Transcriptions => "transcriptions",
        ContentKind.Images => "images",
        ContentKind.Videos => "videos",
        ContentKind.Speech => "speech",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

public sealed record ContentEntry(string Id, string ETag, DateTimeOffset UpdatedAt, IReadOnlyDictionary<string, string> Metadata);
public sealed record StoredContent(ContentEntry Entry, ReadOnlyMemory<byte> Json);
/// <summary>Continuation is null at the end. An empty Items list may still have a continuation.</summary>
public sealed record StorePage(IReadOnlyList<ContentEntry> Items, string? Continuation);
public enum WriteStatus { Written, Missing, PreconditionFailed }
public sealed record StoreWrite(WriteStatus Status, string? ETag = null);

/// <summary>Conditional storage operations. All operations must enforce the supplied owner and kind.</summary>
public interface IContentStore
{
    Task<StorePage> ListAsync(ContentOwner owner, ContentKind kind, int pageSize, string? continuation, CancellationToken ct);
    Task<StoredContent?> ReadAsync(ContentOwner owner, ContentKind kind, string id, CancellationToken ct);
    Task<ContentEntry?> GetEntryAsync(ContentOwner owner, ContentKind kind, string id, CancellationToken ct);

    /// <summary>Create only if absent (null expectedETag), otherwise replace only the matching revision.</summary>
    Task<StoreWrite> WriteAsync(ContentOwner owner, ContentKind kind, string id, ReadOnlyMemory<byte> json,
        IReadOnlyDictionary<string, string> metadata, string? expectedETag, CancellationToken ct);

    Task<WriteStatus> DeleteAsync(ContentOwner owner, ContentKind kind, string id, string expectedETag, CancellationToken ct);
}

/// <summary>Optional access to legacy AIHappey conversation sidecars, only within the current owner and conversation.</summary>
public interface ILegacyConversationAttachments
{
    Task<byte[]?> ReadAsync(ContentOwner owner, string conversationId, string sha256, CancellationToken ct);
}

public static class ContentIds
{
    public static bool IsValid(string? value) => value is { Length: >= 1 and <= 160 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static bool IsValid(ContentKind kind, string? value) => IsValid(value)
        && !(kind == ContentKind.Conversations && string.Equals(value, "search", StringComparison.OrdinalIgnoreCase));
}
