using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Streaik.Content.AzureAuth;
using Streaik.Content.V1;

namespace Streaik.Content.Tests;

internal sealed class TestHost(WebApplication app) : IAsyncDisposable
{
    public IServiceProvider Services => app.Services;

    public static async Task<TestHost> StartAsync(IContentStore store, ILegacyConversationAttachments? attachments = null,
        EntraContentAccess? entra = null, int maxBytes = 65536)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("test", null);
        if (entra is null) builder.Services.AddStreaikContent<SubjectResolver>(o => o.MaxDocumentBytes = maxBytes);
        else
        {
            builder.Services.AddSingleton(entra);
            builder.Services.AddStreaikContent<EntraContentOwnerResolver>(o => o.MaxDocumentBytes = maxBytes);
        }
        builder.Services.AddSingleton(store);
        if (attachments is not null) builder.Services.AddSingleton(attachments);
        builder.Services.AddProblemDetails();
        builder.Services.AddContentOpenApi();
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapStreaikContent();
        app.MapContentReference();
        await app.StartAsync();
        return new TestHost(app);
    }

    public HttpClient Client(string? subject = "alice", Guid? oid = null, Guid? tenant = null)
    {
        var client = app.GetTestClient();
        if (subject is not null) client.DefaultRequestHeaders.Add("X-Test-Subject", subject);
        if (oid is not null) client.DefaultRequestHeaders.Add("X-Test-Oid", oid.Value.ToString("D"));
        if (tenant is not null) client.DefaultRequestHeaders.Add("X-Test-Tenant", tenant.Value.ToString("D"));
        return client;
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    private sealed class SubjectResolver : IContentOwnerResolver
    {
        public ContentOwner? Resolve(ClaimsPrincipal principal) => principal.FindFirstValue("sub") is { } subject && subject != "unmapped"
            ? ContentOwner.FromSubject("test", subject) : null;
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var subject = Request.Headers["X-Test-Subject"].ToString();
            if (subject.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([
                new Claim("sub", subject), new Claim("oid", Request.Headers["X-Test-Oid"].ToString()),
                new Claim("tid", Request.Headers["X-Test-Tenant"].ToString()), new Claim("scp", "access_as_user")
            ], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}

internal sealed class MemoryStore(string? terminalMarker = null) : IContentStore
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Owner, ContentKind Kind, string Id), StoredContent> _data = [];
    private int _revision;
    public int Reads { get; private set; }
    public int Conflicts { get; private set; }
    public Func<Task>? BeforeConditionalWrite { get; set; }

    public Task<StorePage> ListAsync(ContentOwner owner, ContentKind kind, int pageSize, string? continuation, CancellationToken ct)
    {
        lock (_gate)
        {
            var ordered = _data.Where(item => item.Key.Owner == owner.Key && item.Key.Kind == kind)
                .Select(item => item.Value.Entry).OrderBy(entry => entry.Id, StringComparer.Ordinal)
                .Where(entry => continuation is null || string.CompareOrdinal(entry.Id, continuation) > 0).Take(pageSize + 1).ToArray();
            return Task.FromResult(new StorePage(ordered.Take(pageSize).ToArray(), ordered.Length > pageSize ? ordered[pageSize - 1].Id : terminalMarker));
        }
    }

    public Task<StoredContent?> ReadAsync(ContentOwner owner, ContentKind kind, string id, CancellationToken ct)
    {
        lock (_gate)
        {
            Reads++;
            return Task.FromResult(_data.GetValueOrDefault((owner.Key, kind, id)));
        }
    }

    public Task<ContentEntry?> GetEntryAsync(ContentOwner owner, ContentKind kind, string id, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_data.GetValueOrDefault((owner.Key, kind, id))?.Entry);
    }

    public async Task<StoreWrite> WriteAsync(ContentOwner owner, ContentKind kind, string id, ReadOnlyMemory<byte> json,
        IReadOnlyDictionary<string, string> metadata, string? expectedETag, CancellationToken ct)
    {
        if (expectedETag is not null && BeforeConditionalWrite is { } wait) await wait();
        lock (_gate)
        {
            var key = (owner.Key, kind, id);
            var current = _data.GetValueOrDefault(key);
            if (current?.Entry.ETag != expectedETag)
            {
                Conflicts++;
                return new StoreWrite(current is null ? WriteStatus.Missing : WriteStatus.PreconditionFailed);
            }
            var etag = $"\"{++_revision}\"";
            _data[key] = new StoredContent(new ContentEntry(id, etag, DateTimeOffset.UtcNow, metadata), json);
            return new StoreWrite(WriteStatus.Written, etag);
        }
    }

    public Task<WriteStatus> DeleteAsync(ContentOwner owner, ContentKind kind, string id, string expectedETag, CancellationToken ct)
    {
        lock (_gate)
        {
            var key = (owner.Key, kind, id);
            if (!_data.TryGetValue(key, out var current)) return Task.FromResult(WriteStatus.Missing);
            if (current.Entry.ETag != expectedETag) return Task.FromResult(WriteStatus.PreconditionFailed);
            _data.Remove(key);
            return Task.FromResult(WriteStatus.Written);
        }
    }
}
