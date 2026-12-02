using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Streaik.Content.V1;

public static partial class ContentApi
{
    private const ContentKind Conversations = ContentKind.Conversations;

    private static void MapConversationOperations(RouteGroupBuilder group)
    {
        group.MapGet("/search", SearchAsync).WithName("SearchConversations").WithSummary("Search conversation text")
            .WithDescription("Scans a bounded page of conversations. Matches all query words in a text part and returns the first hit per conversation. Follow nextCursor even on empty pages.")
            .Produces<ContentPage<ConversationSearchHit>>().Problems(400);

        group.MapPatch("/{id}", PatchMetadataAsync).WithName("PatchConversationMetadata")
            .WithSummary("Replace conversation metadata without sending messages")
            .WithDescription("Send an object containing only metadata. Use null to clear it.")
            .Accepts<JsonObject>("application/json").Produces(204).Problems(400, 404, 409, 412, 413, 415);

        group.MapGet("/{id}/messages/{messageId}", (string id, string messageId, HttpContext http, IContentStore store,
            CancellationToken ct) => GetAsync(http, store, Conversations, id, messageId, ct))
            .WithName("GetConversationMessage").WithSummary("Read one UI message")
            .Produces<JsonObject>().Problems(400, 404, 409);

        group.MapPost("/{id}/messages", AppendMessageAsync).WithName("AppendConversationMessage")
            .WithSummary("Append one UI message")
            .WithDescription("Accepts a Vercel UI message. Retrying an existing message id is a no-op; use PATCH to edit it.")
            .Accepts<JsonObject>("application/json").Produces(201).Produces(204).Problems(400, 404, 409, 412, 413, 415);

        group.MapPatch("/{id}/messages/{messageId}", PatchMessageAsync).WithName("PatchConversationMessage")
            .WithSummary("Patch one UI message")
            .WithDescription("Send changed top-level message fields only. Fields replace their prior values; id cannot change. Metadata may be null.")
            .Accepts<JsonObject>("application/json").Produces(204).Problems(400, 404, 409, 412, 413, 415);

        group.MapDelete("/{id}/messages/{messageId}", DeleteMessageAsync).WithName("DeleteConversationMessage")
            .WithSummary("Delete one UI message").Produces(204).Problems(400, 404, 409, 412, 413);
    }

    private static async Task<IResult> SearchAsync(string? query, int? limit, string? cursor, HttpContext http,
        IContentStore store, CancellationToken ct)
    {
        query = query?.Trim();
        if (string.IsNullOrWhiteSpace(query) || query.Length > 256) return Problem(400, "query must contain 1 to 256 characters.");
        var size = limit ?? SearchPageLimit;
        if (size is < 1 or > SearchPageLimit) return Problem(400, $"limit must be between 1 and {SearchPageLimit}.");
        var audience = "conversations/search:" + query;
        var owner = Owner(http);
        if (!TryContinuation(http, owner, audience, cursor, out var marker)) return Problem(400, "Invalid cursor.");
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var page = await store.ListAsync(owner, Conversations, size, marker, ct);
        var hits = new List<ConversationSearchHit>();
        foreach (var entry in page.Items)
        {
            var stored = await store.ReadAsync(owner, Conversations, entry.Id, ct);
            if (stored is not null && ContentDocuments.Search(ContentDocuments.Parse(stored), terms) is { } hit) hits.Add(hit);
        }
        return Results.Ok(new ContentPage<ConversationSearchHit>(hits, Cursor(http, owner, audience, page.Continuation)));
    }

    private static async Task<IResult> PatchMetadataAsync(string id, HttpContext http, IContentStore store, CancellationToken ct)
    {
        if (!ContentIds.IsValid(Conversations, id)) return InvalidId();
        if (!TryIfMatch(http, out var expected)) return InvalidIfMatch();
        var (patch, error) = await ReadBodyAsync(http, ct);
        if (patch is null) return error!;
        if (patch.Count != 1 || !patch.TryGetPropertyValue("metadata", out var metadata) || metadata is not (null or JsonObject))
            return Problem(400, "Send only metadata, an object or null.");
        return await MutateAsync(http, store, id, expected, (doc, _) =>
        {
            doc["metadata"] = metadata?.DeepClone();
            return Mutation.Changed;
        }, ct);
    }

    private static async Task<IResult> AppendMessageAsync(string id, HttpContext http, IContentStore store, CancellationToken ct)
    {
        if (!ContentIds.IsValid(Conversations, id)) return InvalidId();
        if (!TryIfMatch(http, out var expected)) return InvalidIfMatch();
        var (message, error) = await ReadBodyAsync(http, ct);
        if (message is null) return error!;
        if (ContentDocuments.ValidateMessage(message) is { } validation) return Problem(400, validation);
        var messageId = ContentDocuments.Id(message)!;
        return await MutateAsync(http, store, id, expected, (_, messages) =>
        {
            if (ContentDocuments.MessageIndex(messages, messageId) >= 0) return Mutation.NoChange;
            messages.Add(message.DeepClone());
            return Mutation.Changed;
        }, ct, $"{Location(http, Conversations, id)}/messages/{messageId}");
    }

    private static async Task<IResult> PatchMessageAsync(string id, string messageId, HttpContext http, IContentStore store,
        CancellationToken ct)
    {
        if (!ContentIds.IsValid(Conversations, id) || !ContentIds.IsValid(messageId)) return InvalidId();
        if (!TryIfMatch(http, out var expected)) return InvalidIfMatch();
        var (patch, error) = await ReadBodyAsync(http, ct);
        if (patch is null) return error!;
        if (patch.Count == 0 || patch.ContainsKey("id")) return Problem(400, "Send changed message fields, excluding id.");
        if (patch.TryGetPropertyValue("role", out var role) && !ContentDocuments.IsRole(role)) return Problem(400, "Invalid message role.");
        if (patch.TryGetPropertyValue("parts", out var value))
        {
            if (value is not JsonArray parts) return Problem(400, "parts must be an array.");
            if (ContentDocuments.ValidateParts(parts) is { } validation) return Problem(400, validation);
        }

        return await MutateAsync(http, store, id, expected, (_, messages) =>
        {
            var index = ContentDocuments.MessageIndex(messages, messageId);
            if (index < 0) return Mutation.Missing;
            var message = (JsonObject)messages[index]!;
            foreach (var field in patch) message[field.Key] = field.Value?.DeepClone();
            return Mutation.Changed;
        }, ct);
    }

    private static async Task<IResult> DeleteMessageAsync(string id, string messageId, HttpContext http, IContentStore store,
        CancellationToken ct)
    {
        if (!ContentIds.IsValid(Conversations, id) || !ContentIds.IsValid(messageId)) return InvalidId();
        if (!TryIfMatch(http, out var expected)) return InvalidIfMatch();
        return await MutateAsync(http, store, id, expected, (_, messages) =>
        {
            var index = ContentDocuments.MessageIndex(messages, messageId);
            if (index < 0) return Mutation.Missing;
            messages.RemoveAt(index);
            return Mutation.Changed;
        }, ct);
    }

    private enum Mutation { Changed, NoChange, Missing }

    private static async Task<IResult> MutateAsync(HttpContext http, IContentStore store, string id, string? expected,
        Func<JsonObject, JsonArray, Mutation> mutate, CancellationToken ct, string? createdAt = null)
    {
        var owner = Owner(http);
        for (var attempt = 0; attempt < MutationAttempts; attempt++)
        {
            var stored = await store.ReadAsync(owner, Conversations, id, ct);
            if (stored is null) return NotFound();
            if (expected is not null && stored.Entry.ETag != expected) return Stale();
            var doc = ContentDocuments.Parse(stored);
            var mutation = mutate(doc, ContentDocuments.Messages(doc));
            if (mutation == Mutation.Missing) return NotFound();
            if (mutation == Mutation.NoChange)
            {
                SetRevision(http, stored.Entry.ETag);
                return Results.NoContent();
            }

            var write = await WriteAsync(http, store, Conversations, id, doc, stored.Entry.ETag, ct);
            if (write is null) return TooLarge();
            if (write.Status == WriteStatus.Missing) return NotFound();
            if (write.Status == WriteStatus.Written)
            {
                SetRevision(http, write.ETag);
                return createdAt is null ? Results.NoContent() : Results.Created(createdAt, null);
            }

            if (expected is not null) return Stale();
            if (attempt + 1 < MutationAttempts) await Task.Delay(15 * (attempt + 1), ct);
        }
        return Busy();
    }
}
