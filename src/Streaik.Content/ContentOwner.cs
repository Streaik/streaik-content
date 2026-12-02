using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;

namespace Streaik.Content;

/// <summary>A stable, storage-safe account key issued by a trusted host, never by a request body.</summary>
public sealed class ContentOwner
{
    private ContentOwner(string authority, string subject, Guid? legacyObjectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authority);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        Key = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { authority, subject })));
        LegacyObjectId = legacyObjectId;
    }

    public string Key { get; }
    public Guid? LegacyObjectId { get; }

    public static ContentOwner FromSubject(string authority, string subject) => new(authority, subject, null);

    /// <summary>For a host that has already validated a delegated Entra user in the configured cutover tenant.</summary>
    public static ContentOwner FromEntra(Guid tenantId, Guid objectId, bool legacyCutover = false)
    {
        if (tenantId == Guid.Empty || objectId == Guid.Empty)
            throw new ArgumentException("A non-empty tenant and object ID are required.");
        return new ContentOwner($"entra:{tenantId:D}", objectId.ToString("D"), legacyCutover ? objectId : null);
    }
}

public interface IContentOwnerResolver
{
    /// <summary>Return null if the authenticated principal does not represent an eligible account.</summary>
    ContentOwner? Resolve(ClaimsPrincipal principal);
}
