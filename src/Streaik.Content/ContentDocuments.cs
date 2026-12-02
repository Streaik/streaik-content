using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Content;

public sealed record ContentSummary(string Id, DateTimeOffset UpdatedAt, string? Name, int? MessageCount, DateTimeOffset? ActivityAt);
public sealed record ConversationSearchHit(string ConversationId, string MessageId, int MessageIndex,
    string? Role, int PartIndex, int MatchIndex, string Snippet);
public sealed record ContentPage<T>(IReadOnlyList<T> Items, string? NextCursor);

internal static class ContentDocuments
{
    private const string Reference = "aihappey-attachment:sha256:";
    private const string NameKey = "aihname";
    private const string CountKey = "aihmessagecount";
    private const string ActivityKey = "aihactivityat";

    internal static string? String(JsonNode? value) => value is JsonValue json && json.TryGetValue<string>(out var s) ? s : null;
    internal static string? Id(JsonObject obj) => String(obj["id"]);
    internal static JsonArray Messages(JsonObject obj) => obj["messages"] as JsonArray
        ?? throw new InvalidDataException("Stored conversation is missing its messages array.");

    internal static JsonObject Parse(StoredContent document)
    {
        var obj = JsonNode.Parse(document.Json.Span) as JsonObject;
        return obj is not null && Id(obj) == document.Entry.Id ? obj : throw new InvalidDataException("Invalid stored content document.");
    }

    internal static string? Validate(ContentKind kind, JsonObject doc)
    {
        if (!ContentIds.IsValid(kind, Id(doc))) return "A valid document id is required.";
        if (kind != ContentKind.Conversations) return null;
        if (doc["messages"] is not JsonArray messages) return "A conversation requires a messages array.";
        if (doc["metadata"] is not (null or JsonObject)) return "Conversation metadata must be an object or null.";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in messages)
        {
            if (node is not JsonObject message) return "Messages must be JSON objects.";
            if (ValidateMessage(message) is { } error) return error;
            if (!ids.Add(Id(message)!)) return "Message ids must be unique in a conversation.";
        }
        return null;
    }

    internal static string? ValidateMessage(JsonObject message)
    {
        if (!ContentIds.IsValid(Id(message))) return "A valid message id is required.";
        if (!IsRole(message["role"])) return "A message requires a system, user, or assistant role.";
        if (message["parts"] is not JsonArray parts) return "A message requires a parts array.";
        return ValidateParts(parts);
    }

    internal static bool IsRole(JsonNode? node) => String(node) is "system" or "user" or "assistant";

    internal static string? ValidateParts(JsonArray parts)
    {
        foreach (var node in parts)
        {
            if (node is not JsonObject part || string.IsNullOrWhiteSpace(String(part["type"])))
                return "Each message part requires a type.";
            if (IsFile(part) && String(part["url"])?.StartsWith(Reference, StringComparison.OrdinalIgnoreCase) == true)
                return "Internal attachment references cannot be submitted.";
        }
        return null;
    }

    internal static int MessageIndex(JsonArray messages, string id)
    {
        for (var i = 0; i < messages.Count; i++)
            if (messages[i] is JsonObject message && Id(message) == id) return i;
        return -1;
    }

    internal static async Task HydrateAsync(ContentOwner owner, string id, IEnumerable<JsonNode?> messages,
        ILegacyConversationAttachments? store, CancellationToken ct)
    {
        if (owner.LegacyObjectId is null || store is null) return;
        var references = messages.OfType<JsonObject>().SelectMany(Parts).Where(IsFile)
            .Select(part => (Part: part, Url: String(part["url"])))
            .Where(item => item.Url?.StartsWith(Reference, StringComparison.OrdinalIgnoreCase) == true)
            .GroupBy(item => item.Url![Reference.Length..], StringComparer.Ordinal);
        foreach (var group in references)
        {
            var hash = group.Key;
            if (hash.Length != 64 || !hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                throw new InvalidDataException("Invalid legacy attachment reference.");
            var bytes = await store.ReadAsync(owner, id, hash, ct);
            if (bytes is null || !Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(hash, StringComparison.Ordinal))
                throw new InvalidDataException("A legacy conversation attachment is missing or failed its integrity check.");
            var base64 = Convert.ToBase64String(bytes);
            foreach (var item in group)
            {
                var mediaType = String(item.Part["mediaType"]);
                if (mediaType is not { Length: > 0 and <= 128 } || !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mediaType, out var parsed)
                    || parsed.Parameters.Count != 0 || parsed.MediaType is null || !parsed.MediaType.Contains('/'))
                    mediaType = "application/octet-stream";
                item.Part["url"] = $"data:{mediaType};base64,{base64}";
            }
        }
    }

    internal static Dictionary<string, string> Metadata(ContentKind kind, JsonObject doc, DateTimeOffset now)
    {
        if (kind != ContentKind.Conversations) return [];
        var summary = SummaryFromDocument(Id(doc)!, now, doc);
        return new()
        {
            [NameKey] = Convert.ToBase64String(Encoding.UTF8.GetBytes(summary.Name!)).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            [CountKey] = summary.MessageCount!.Value.ToString(CultureInfo.InvariantCulture),
            [ActivityKey] = summary.ActivityAt!.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
        };
    }

    internal static ContentSummary? SummaryFromMetadata(ContentKind kind, ContentEntry entry)
    {
        if (kind != ContentKind.Conversations) return new(entry.Id, entry.UpdatedAt, null, null, null);
        var metadata = entry.Metadata;
        if (metadata.TryGetValue(NameKey, out var encoded) && metadata.TryGetValue(CountKey, out var count)
            && int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var messageCount)
            && metadata.TryGetValue(ActivityKey, out var timestamp) && ParseDate(timestamp) is { } activityAt)
        {
            try
            {
                encoded = encoded.Replace('-', '+').Replace('_', '/');
                encoded = encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '=');
                return new ContentSummary(entry.Id, entry.UpdatedAt, Encoding.UTF8.GetString(Convert.FromBase64String(encoded)), messageCount, activityAt);
            }
            catch (FormatException) { }
        }
        return null;
    }

    internal static ContentSummary SummaryFromDocument(string id, DateTimeOffset updatedAt, JsonObject doc)
    {
        var metadata = doc["metadata"] as JsonObject;
        var name = String(metadata?["name"]);
        name = string.IsNullOrWhiteSpace(name) ? "New chat" : string.Concat(name.EnumerateRunes().Take(256));
        var messages = Messages(doc);
        var activityAt = ParseDate(String(metadata?["updatedAt"]));
        if (activityAt is null)
            activityAt = messages.OfType<JsonObject>().Select(m => ParseDate(String((m["metadata"] as JsonObject)?["timestamp"]))).Max();
        return new(id, updatedAt, name, messages.Count, activityAt ?? updatedAt);
    }

    internal static ConversationSearchHit? Search(JsonObject doc, string[] terms)
    {
        var messages = Messages(doc);
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i] is not JsonObject message || Id(message) is not { } messageId || message["parts"] is not JsonArray parts) continue;
            for (var j = 0; j < parts.Count; j++)
            {
                if (parts[j] is not JsonObject part || String(part["type"]) != "text" || String(part["text"]) is not { } text) continue;
                var first = int.MaxValue;
                foreach (var term in terms)
                {
                    var index = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                    if (index < 0) { first = -1; break; }
                    first = Math.Min(index, first);
                }
                if (first < 0) continue;
                var start = Math.Max(0, first - 80);
                var end = Math.Min(text.Length, start + 260);
                if (start > 0 && char.IsLowSurrogate(text[start])) start--;
                if (end < text.Length && char.IsLowSurrogate(text[end])) end++;
                var snippet = $"{(start > 0 ? "…" : "")}{text[start..end]}{(end < text.Length ? "…" : "")}";
                return new(Id(doc)!, messageId, i, String(message["role"]), j, first, snippet);
            }
        }
        return null;
    }

    private static IEnumerable<JsonObject> Parts(JsonObject message) =>
        message["parts"] is JsonArray parts ? parts.OfType<JsonObject>() : [];
    private static bool IsFile(JsonObject part) => String(part["type"]) == "file";
    private static DateTimeOffset? ParseDate(string? text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : null;
}
