using System.Security.Claims;

namespace Streaik.Content.AzureAuth;

public sealed record EntraContentAccess(Guid TenantId, string DelegatedScope, bool LegacyCutover);

public sealed class EntraContentOwnerResolver(EntraContentAccess access) : IContentOwnerResolver
{
    private const string MappedClaim = "http://schemas.microsoft.com/identity/claims/";

    public ContentOwner? Resolve(ClaimsPrincipal principal)
    {
        // Only validated delegated user tokens for the configured tenant may access the store.
        var identities = principal.Identities.Where(identity => identity.IsAuthenticated).ToArray();
        if (identities.Length != 1) return null;
        var identity = identities[0];
        if (!TryGuid(identity, "tid", "tenantid", out var tenant) || tenant != access.TenantId
            || !TryGuid(identity, "oid", "objectidentifier", out var oid)) return null;

        var scopes = identity.FindAll("scp").Concat(identity.FindAll(MappedClaim + "scope"))
            .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return scopes.Contains(access.DelegatedScope, StringComparer.Ordinal)
            ? ContentOwner.FromEntra(tenant, oid, access.LegacyCutover)
            : null;
    }

    private static bool TryGuid(ClaimsIdentity identity, string claim, string mappedClaim, out Guid value)
    {
        value = default;
        var values = identity.FindAll(claim).Concat(identity.FindAll(MappedClaim + mappedClaim))
            .Select(c => c.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return values.Length == 1 && Guid.TryParseExact(values[0], "D", out value) && value != Guid.Empty;
    }
}
