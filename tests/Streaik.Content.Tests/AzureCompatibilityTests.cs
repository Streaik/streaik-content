using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Streaik.Content.AzureAuth;
using Streaik.Content.AzureBlob;
using Xunit;
using static Streaik.Content.Tests.ContentApiTests;

namespace Streaik.Content.Tests;

public sealed class AzureCompatibilityTests
{
    private const string ConnectionEnvironment = "STREAIK_CONTENT_TEST_STORAGE";
    private const string Root = "/v1/conversations";

    [Fact]
    public void EntraRequiresOneAuthenticatedDelegatedUserInTheConfiguredTenant()
    {
        var tenant = Guid.NewGuid();
        var oid = Guid.NewGuid();
        var access = new EntraContentAccess(tenant, "content.readwrite", true);
        var resolver = new EntraContentOwnerResolver(access);
        var tidClaim = new Claim("tid", tenant.ToString());
        var oidClaim = new Claim("oid", oid.ToString());
        var scope = new Claim("scp", "different content.readwrite");
        ClaimsPrincipal User(params Claim[] claims) => new(new ClaimsIdentity(claims, "Bearer"));

        Assert.Equal(oid, resolver.Resolve(User(tidClaim, oidClaim, scope))?.LegacyObjectId);
        Assert.Equal(oid, resolver.Resolve(User(new Claim("http://schemas.microsoft.com/identity/claims/tenantid", tenant.ToString()),
            new Claim("http://schemas.microsoft.com/identity/claims/objectidentifier", oid.ToString()),
            new Claim("http://schemas.microsoft.com/identity/claims/scope", "content.readwrite")))?.LegacyObjectId);
        Assert.Null(resolver.Resolve(User(oidClaim, scope, new Claim("tid", Guid.NewGuid().ToString()))));
        Assert.Null(resolver.Resolve(User(tidClaim, scope)));
        Assert.Null(resolver.Resolve(User(tidClaim, oidClaim, scope, new Claim("oid", Guid.NewGuid().ToString()))));
        Assert.Null(resolver.Resolve(User(tidClaim, oidClaim, new Claim("roles", "content.readwrite"))));
        Assert.Null(resolver.Resolve(new ClaimsPrincipal(new ClaimsIdentity(new[] { tidClaim, oidClaim, scope }))));
        var fresh = new EntraContentOwnerResolver(access with { LegacyCutover = false }).Resolve(User(tidClaim, oidClaim, scope))!;
        Assert.Null(fresh.LegacyObjectId);
        Assert.NotEqual(fresh.Key, ContentOwner.FromEntra(Guid.NewGuid(), oid).Key);
    }

    [Fact]
    public async Task LegacyReadsVerifyAttachmentIntegrityAndNeverWriteOnRead()
    {
        var tenant = Guid.NewGuid();
        var oid = Guid.NewGuid();
        var owner = ContentOwner.FromEntra(tenant, oid, true);
        var store = new MemoryStore();
        var attachments = new AttachmentFixture(owner);
        var hash = Convert.ToHexStringLower(SHA256.HashData(AttachmentFixture.Bytes));
        var doc = LegacyJson(hash);
        var write = await store.WriteAsync(owner, ContentKind.Conversations, "legacy", BinaryData.FromString(doc).ToMemory(),
            new Dictionary<string, string>(), null, CancellationToken.None);
        await using var host = await TestHost.StartAsync(store, attachments, new EntraContentAccess(tenant, "access_as_user", true));
        using var client = host.Client(oid: oid, tenant: tenant);
        var page = await Read(await client.GetAsync(Root));
        Assert.Equal("Legacy 🧪", page["items"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(0, attachments.Reads);
        var message = await Read(await client.GetAsync(Root + "/legacy/messages/old"));
        Assert.Equal("data:image/png;base64,AQID", message["parts"]![0]!["url"]!.GetValue<string>());
        Assert.True(message["parts"]![0]!["futureField"]!.GetValue<bool>());
        var stored = await store.ReadAsync(owner, ContentKind.Conversations, "legacy", CancellationToken.None);
        Assert.Equal(write.ETag, stored!.Entry.ETag);
        Assert.Contains("aihappey-attachment:sha256:", BinaryData.FromBytes(stored.Json).ToString());

        attachments.Corrupt = true;
        Assert.Equal(HttpStatusCode.InternalServerError, (await client.GetAsync(Root + "/legacy")).StatusCode);
    }

    [AzuriteFact]
    public async Task AzureBlobCutoverReadsTheExistingLayoutAndKeepsNewStorageIsolated()
    {
        var service = new BlobServiceClient(Environment.GetEnvironmentVariable(ConnectionEnvironment));
        var content = service.GetBlobContainerClient($"content-test-{Guid.NewGuid():N}");
        var legacy = service.GetBlobContainerClient($"legacy-test-{Guid.NewGuid():N}");
        try
        {
            await content.CreateAsync();
            await legacy.CreateAsync();
            var tenant = Guid.NewGuid();
            var oid = Guid.NewGuid();
            var strangerOid = Guid.NewGuid();
            var hash = Convert.ToHexStringLower(SHA256.HashData(AttachmentFixture.Bytes));
            var legacyDoc = legacy.GetBlobClient($"{oid:D}/legacy.json");
            var sidecar = legacy.GetBlobClient($"{oid:D}/legacy/attachments/{hash}");
            var strangerDoc = legacy.GetBlobClient($"{strangerOid:D}/other.json");
            await legacyDoc.UploadAsync(BinaryData.FromString(LegacyJson(hash)), new BlobUploadOptions
            {
                Metadata = new Dictionary<string, string>
                {
                    ["aihname"] = "SGVsbG8", ["aihmessagecount"] = "1", ["aihactivityat"] = "2025-11-20T10:00:00Z"
                }
            });
            await sidecar.UploadAsync(new BinaryData(AttachmentFixture.Bytes));
            await strangerDoc.UploadAsync(BinaryData.FromString("""{"id":"other","messages":[]}"""));
            await legacy.GetBlobClient("default/no-owner.json").UploadAsync(BinaryData.FromString("""{"id":"no-owner","messages":[]}"""));
            var store = new AzureBlobContentStore(content, legacy);

            await using (var fresh = await TestHost.StartAsync(store, store, new(tenant, "access_as_user", false)))
            {
                using var client = fresh.Client(oid: oid, tenant: tenant);
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Root + "/legacy")).StatusCode);
                await ExpectCreate(client, Root, """{"id":"legacy","messages":[],"metadata":{"name":"Fresh record"}}""");
            }
            await using (var cutover = await TestHost.StartAsync(store, store, new(tenant, "access_as_user", true)))
            {
                using var client = cutover.Client(oid: oid, tenant: tenant);
                using var stranger = cutover.Client(oid: strangerOid, tenant: tenant);
                using var wrongTenant = cutover.Client(oid: oid, tenant: Guid.NewGuid());
                Assert.Equal(HttpStatusCode.Forbidden, (await wrongTenant.GetAsync(Root)).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(Root + "/legacy")).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Root + "/no-owner")).StatusCode);
                var list = (await Read(await client.GetAsync(Root)))["items"]!.AsArray();
                Assert.Equal("Hello", Assert.Single(list)!["name"]!.GetValue<string>());
                var original = await client.GetAsync(Root + "/legacy");
                Assert.Equal("data:image/png;base64,AQID", (await Read(original))["messages"]![0]!["parts"]![0]!["url"]!.GetValue<string>());
                var appended = await ExpectCreate(client, Root + "/legacy/messages", """{"id":"new","role":"assistant","parts":[{"type":"text","text":"A new turn"}]}""");
                Assert.NotEqual(original.Headers.ETag, appended.Headers.ETag);
                var persisted = JsonNode.Parse((await legacyDoc.DownloadContentAsync()).Value.Content.ToString());
                Assert.Equal("aihappey-attachment:sha256:" + hash, persisted!["messages"]![0]!["parts"]![0]!["url"]!.GetValue<string>());
                Assert.Equal(2, persisted["messages"]!.AsArray().Count);
                Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(Root + "/legacy")).StatusCode);
                Assert.False((await legacyDoc.ExistsAsync()).Value);
                Assert.False((await sidecar.ExistsAsync()).Value);
                Assert.True((await strangerDoc.ExistsAsync()).Value);
                await ExpectCreate(client, "/v1/images", """{"id":"one","imageResponse":{"images":[]}}""");
                var key = ContentOwner.FromEntra(tenant, oid).Key;
                Assert.True((await content.GetBlobClient($"images/{key}/one.json").ExistsAsync()).Value);
                Assert.True((await content.GetBlobClient($"conversations/{key}/legacy.json").ExistsAsync()).Value);
            }
        }
        finally
        {
            await legacy.DeleteIfExistsAsync();
            await content.DeleteIfExistsAsync();
        }
    }

    private static string LegacyJson(string hash) =>
        $$$"""{"id":"legacy","messages":[{"id":"old","role":"user","parts":[{"type":"file","url":"aihappey-attachment:sha256:{{{hash}}}","mediaType":"image/png","futureField":true}]}],"metadata":{"name":"Legacy 🧪"}}""";

    private sealed class AttachmentFixture(ContentOwner expected) : ILegacyConversationAttachments
    {
        internal static readonly byte[] Bytes = [1, 2, 3];
        public int Reads { get; private set; }
        public bool Corrupt { get; set; }
        public Task<byte[]?> ReadAsync(ContentOwner owner, string conversationId, string sha256, CancellationToken ct)
        {
            Assert.Equal(expected.Key, owner.Key);
            Assert.Equal(expected.LegacyObjectId, owner.LegacyObjectId);
            Assert.Equal("legacy", conversationId);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Bytes)), sha256);
            Reads++;
            return Task.FromResult<byte[]?>(Corrupt ? [3, 2, 1] : Bytes);
        }
    }

    public sealed class AzuriteFactAttribute : FactAttribute
    {
        public AzuriteFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionEnvironment)))
                Skip = $"Set {ConnectionEnvironment} to run against Azurite or a disposable storage account.";
        }
    }
}
