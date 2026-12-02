using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Streaik.Content.V1;

public sealed class ContentOptions
{
    /// <summary>Maximum size of both a write request and the resulting stored JSON document.</summary>
    public int MaxDocumentBytes { get; set; } = 128 * 1024 * 1024;
}

public static partial class ContentApi
{
    private const int PageLimit = 100;
    private const int SearchPageLimit = 20;
    private const int MutationAttempts = 5;

    public static IServiceCollection AddStreaikContent<TOwnerResolver>(this IServiceCollection services,
        Action<ContentOptions>? configure = null) where TOwnerResolver : class, IContentOwnerResolver
    {
        services.AddScoped<IContentOwnerResolver, TOwnerResolver>();
        services.AddDataProtection();
        services.AddAuthorization();
        var options = services.AddOptions<ContentOptions>();
        if (configure is not null) options.Configure(configure);
        options.Validate(o => o.MaxDocumentBytes is > 0 and <= 512 * 1024 * 1024,
            "Content document limit must be between 1 byte and 512 MiB.").ValidateOnStart();
        return services;
    }

    public static RouteGroupBuilder MapStreaikContent(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapGroup("/v1").RequireAuthorization();
        v1.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            http.Response.Headers.CacheControl = "no-store";
            var owner = http.RequestServices.GetRequiredService<IContentOwnerResolver>().Resolve(http.User);
            if (owner is null) return Results.Forbid();
            http.Features.Set(owner);
            return await next(context);
        });

        foreach (var kind in Enum.GetValues<ContentKind>())
        {
            var group = v1.MapGroup("/" + kind.Path()).WithTags(kind.ToString());
            var shape = Shape(kind);
            group.MapGet("", (HttpContext http, IContentStore store, int? limit, string? cursor, CancellationToken ct) =>
                ListAsync(http, store, kind, limit, cursor, ct))
                .WithName($"List{kind}").WithSummary($"List {kind.Path()} summaries")
                .WithDescription("Lightweight, paged results in storage order, without media or messages. Follow nextCursor even if items is empty.")
                .Produces<ContentPage<ContentSummary>>().Problems(400);

            group.MapPost("", (HttpContext http, IContentStore store, CancellationToken ct) => CreateAsync(http, store, kind, ct))
                .WithName($"Create{kind}Item").WithSummary($"Create a record in {kind.Path()}")
                .WithDescription($"Client supplies the id. An existing id returns 409. {shape}")
                .Accepts<JsonObject>("application/json").Produces<JsonObject>(201).Problems(400, 409, 413, 415);

            group.MapGet("/{id}", (string id, HttpContext http, IContentStore store, CancellationToken ct) =>
                GetAsync(http, store, kind, id, null, ct))
                .WithName($"Get{kind}Item").WithSummary($"Read a record in {kind.Path()}")
                .WithDescription($"Returns the full virtual UI document. {shape}")
                .Produces<JsonObject>().Problems(kind == ContentKind.Conversations ? [400, 404, 409] : [400, 404]);

            group.MapPut("/{id}", (string id, HttpContext http, IContentStore store, CancellationToken ct) =>
                ReplaceAsync(http, store, kind, id, ct))
                .WithName($"Replace{kind}Item").WithSummary($"Replace a record in {kind.Path()}")
                .WithDescription($"Replaces an existing record. The body id must match the path id. {shape}")
                .Accepts<JsonObject>("application/json").Produces(204).Problems(400, 404, 409, 412, 413, 415);

            group.MapDelete("/{id}", (string id, HttpContext http, IContentStore store, CancellationToken ct) =>
                DeleteAsync(http, store, kind, id, ct))
                .WithName($"Delete{kind}Item").WithSummary($"Delete a record in {kind.Path()}")
                .Produces(204).Problems(400, 404, 409, 412);

            if (kind == ContentKind.Conversations) MapConversationOperations(group);
        }
        return v1;
    }

    private static async Task<IResult> ListAsync(HttpContext http, IContentStore store, ContentKind kind, int? limit,
        string? cursor, CancellationToken ct)
    {
        var size = limit ?? 25;
        if (size is < 1 or > PageLimit) return Problem(400, $"limit must be between 1 and {PageLimit}.");
        var owner = Owner(http);
        if (!TryContinuation(http, owner, kind.Path(), cursor, out var marker)) return Problem(400, "Invalid cursor.");
        var page = await store.ListAsync(owner, kind, size, marker, ct);
        var items = new List<ContentSummary>(page.Items.Count);
        foreach (var entry in page.Items)
        {
            var summary = ContentDocuments.SummaryFromMetadata(kind, entry);
            if (summary is null)
            {
                var stored = await store.ReadAsync(owner, kind, entry.Id, ct);
                if (stored is null) continue;
                summary = ContentDocuments.SummaryFromDocument(entry.Id, stored.Entry.UpdatedAt, ContentDocuments.Parse(stored));
            }
            items.Add(summary);
        }
        return Results.Ok(new ContentPage<ContentSummary>(items, Cursor(http, owner, kind.Path(), page.Continuation)));
    }

    private static async Task<IResult> GetAsync(HttpContext http, IContentStore store, ContentKind kind, string id,
        string? messageId, CancellationToken ct)
    {
        if (!ContentIds.IsValid(kind, id) || (messageId is not null && !ContentIds.IsValid(messageId))) return InvalidId();
        var owner = Owner(http);
        var stored = await store.ReadAsync(owner, kind, id, ct);
        if (stored is null) return NotFound();

        if (kind != ContentKind.Conversations || owner.LegacyObjectId is null && messageId is null)
        {
            SetRevision(http, stored.Entry.ETag);
            return Results.Bytes(stored.Json, "application/json");
        }

        var doc = ContentDocuments.Parse(stored);
        var messages = ContentDocuments.Messages(doc);
        JsonNode result = doc;
        IEnumerable<JsonNode?> toHydrate = messages;
        if (messageId is not null)
        {
            var index = ContentDocuments.MessageIndex(messages, messageId);
            if (index < 0) return NotFound();
            result = messages[index]!;
            toHydrate = [result];
        }

        try
        {
            await ContentDocuments.HydrateAsync(owner, id, toHydrate,
                http.RequestServices.GetService<ILegacyConversationAttachments>(), ct);
        }
        catch (InvalidDataException)
        {
            // A concurrent delete may remove a sidecar after the document was read.
            var latest = await store.ReadAsync(owner, kind, id, ct);
            if (latest is null) return NotFound();
            if (latest.Entry.ETag != stored.Entry.ETag) return Problem(409, "Conversation changed during the read; retry the request.");
            throw;
        }
        SetRevision(http, stored.Entry.ETag);
        return Results.Json(result);
    }

    private static async Task<IResult> CreateAsync(HttpContext http, IContentStore store, ContentKind kind, CancellationToken ct)
    {
        var (doc, error) = await ReadBodyAsync(http, ct);
        if (doc is null) return error!;
        if (ContentDocuments.Validate(kind, doc) is { } validation) return Problem(400, validation);
        var id = ContentDocuments.Id(doc)!;
        var write = await WriteAsync(http, store, kind, id, doc, null, ct);
        if (write is null) return TooLarge();
        if (write.Status != WriteStatus.Written) return Problem(409, "A record with this id already exists.");
        SetRevision(http, write.ETag);
        return Results.Created(Location(http, kind, id), doc);
    }

    private static async Task<IResult> ReplaceAsync(HttpContext http, IContentStore store, ContentKind kind, string id,
        CancellationToken ct)
    {
        if (!ContentIds.IsValid(kind, id)) return InvalidId();
        if (!TryIfMatch(http, out var expected)) return InvalidIfMatch();
        var (doc, error) = await ReadBodyAsync(http, ct);
        if (doc is null) return error!;
        if (ContentDocuments.Id(doc) != id) return Problem(400, "The body id must match the path id.");
        if (ContentDocuments.Validate(kind, doc) is { } validation) return Problem(400, validation);
        var previous = await store.GetEntryAsync(Owner(http), kind, id, ct);
        if (previous is null) return NotFound();
        if (expected is not null && expected != previous.ETag) return Stale();
        var write = await WriteAsync(http, store, kind, id, doc, previous.ETag, ct);
        return write is null ? TooLarge() : WriteResult(http, write.Status, write.ETag, expected);
    }

    private static async Task<IResult> DeleteAsync(HttpContext http, IContentStore store, ContentKind kind, string id,
        CancellationToken ct)
    {
        if (!ContentIds.IsValid(kind, id)) return InvalidId();
        if (!TryIfMatch(http, out var expected)) return InvalidIfMatch();
        var previous = await store.GetEntryAsync(Owner(http), kind, id, ct);
        if (previous is null) return NotFound();
        if (expected is not null && expected != previous.ETag) return Stale();
        var status = await store.DeleteAsync(Owner(http), kind, id, previous.ETag, ct);
        return WriteResult(http, status, null, expected);
    }

    private static async Task<StoreWrite?> WriteAsync(HttpContext http, IContentStore store, ContentKind kind, string id,
        JsonObject doc, string? etag, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(doc);
        if (bytes.Length > MaxBytes(http)) return null;
        return await store.WriteAsync(Owner(http), kind, id, bytes,
            ContentDocuments.Metadata(kind, doc, DateTimeOffset.UtcNow), etag, ct);
    }

    private static async Task<(JsonObject? Body, IResult? Error)> ReadBodyAsync(HttpContext http, CancellationToken ct)
    {
        if (!http.Request.HasJsonContentType()) return (null, Problem(415, "Use application/json for the request body."));
        var maxBytes = MaxBytes(http);
        if (http.Request.ContentLength > maxBytes) return (null, TooLarge());
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size
            && (size.MaxRequestBodySize is null || size.MaxRequestBodySize > maxBytes)) size.MaxRequestBodySize = maxBytes;
        try
        {
            using var doc = await JsonDocument.ParseAsync(http.Request.Body, new JsonDocumentOptions { AllowDuplicateProperties = false }, ct);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? (JsonObject.Create(doc.RootElement.Clone()), null)
                : (null, Problem(400, "The request body must be a JSON object."));
        }
        catch (JsonException) { return (null, Problem(400, "Malformed JSON or duplicate property names.")); }
        catch (BadHttpRequestException e) when (e.StatusCode == 413) { return (null, TooLarge()); }
    }

    private static bool TryIfMatch(HttpContext http, out string? expected)
    {
        expected = null;
        if (!http.Request.Headers.TryGetValue(HeaderNames.IfMatch, out var values)) return true;
        if (values.Count != 1 || !EntityTagHeaderValue.TryParse(values[0], out var tag) || tag.IsWeak || tag == EntityTagHeaderValue.Any)
            return false;
        expected = tag.ToString();
        return true;
    }

    private static IResult WriteResult(HttpContext http, WriteStatus status, string? etag, string? expected)
    {
        if (status == WriteStatus.Missing) return NotFound();
        if (status == WriteStatus.PreconditionFailed) return expected is null ? Busy() : Stale();
        SetRevision(http, etag);
        return Results.NoContent();
    }

    private static RouteHandlerBuilder Problems(this RouteHandlerBuilder route, params int[] statuses)
    {
        route.Produces(401).Produces(403);
        foreach (var status in statuses) route.ProducesProblem(status);
        return route;
    }

    private static string Shape(ContentKind kind) => kind switch
    {
        ContentKind.Conversations => "AIHappey/Streaik { id, messages, metadata? } with Vercel UI messages. Unknown parts and fields are preserved.",
        ContentKind.Transcriptions => "Streaik saved transcript: { id, name, model, timestamp, transcript, audio? }, where audio uses a data URI over HTTP.",
        ContentKind.Images => "AIHappey/Streaik ImageItem: { id, imageResponse } with existing inline image strings.",
        ContentKind.Videos => "Streaik VideoJob (pending, completed or error). Use data URI strings for browser Blob values in videos[].blob.",
        ContentKind.Speech => "Streaik SavedSpeech, with a data URI string for audio over HTTP.",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static ContentOwner Owner(HttpContext http) => http.Features.Get<ContentOwner>()!;
    private static int MaxBytes(HttpContext http) => http.RequestServices.GetRequiredService<IOptions<ContentOptions>>().Value.MaxDocumentBytes;
    private static IDataProtector Protector(HttpContext http, ContentOwner owner, string audience) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("Streaik.Content.V1.Cursor", owner.Key, audience);
    private static string? Cursor(HttpContext http, ContentOwner owner, string audience, string? marker) =>
        string.IsNullOrEmpty(marker) ? null : Protector(http, owner, audience).Protect(marker);

    private static bool TryContinuation(HttpContext http, ContentOwner owner, string audience, string? cursor, out string? marker)
    {
        marker = null;
        if (cursor is null) return true;
        if (cursor.Length is 0 or > 4096) return false;
        try
        {
            var decoded = Protector(http, owner, audience).Unprotect(cursor);
            if (decoded.Length == 0) return false; // An old terminal cursor must not restart the listing.
            marker = decoded;
            return true;
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return false; }
    }

    private static string Location(HttpContext http, ContentKind kind, string id) => $"{http.Request.PathBase}/v1/{kind.Path()}/{id}";
    private static void SetRevision(HttpContext http, string? etag) { if (etag is not null) http.Response.Headers.ETag = etag; }
    private static IResult Problem(int status, string detail) => Results.Problem(statusCode: status, detail: detail);
    private static IResult InvalidId() => Problem(400, "Invalid record or message id.");
    private static IResult InvalidIfMatch() => Problem(400, "If-Match must be a single strong ETag from this resource.");
    private static IResult NotFound() => Problem(404, "The requested record or message was not found.");
    private static IResult TooLarge() => Problem(413, "The request or resulting document exceeds the configured size limit.");
    private static IResult Stale() => Problem(412, "The record has changed since the supplied ETag.");
    private static IResult Busy() => Problem(409, "The record changed during the request; read the latest revision and retry.");
}
