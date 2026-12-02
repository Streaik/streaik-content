using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Streaik.Content.Tests;

public sealed class ContentApiTests
{
    [Theory]
    [InlineData("conversations", """{"id":"item","messages":[{"id":"m1","role":"user","parts":[{"type":"data-future-part","data":{"nested":[1,true,null]}}],"other":123}],"metadata":{"name":"Café","future":true},"unrecognized":42}""")]
    [InlineData("transcriptions", """{"id":"item","name":"Notes","timestamp":1760000000000,"model":"p/m","transcript":{"text":"Hi","segments":[{"text":"Hi","startSecond":0,"endSecond":1,"speaker":"A"}]},"audio":"data:audio/ogg;base64,AA=="}""")]
    [InlineData("images", """{"id":"item","imageResponse":{"images":["AA==","data:image/png;base64,AA=="],"warnings":[],"responses":[],"providerMetadata":{"custom":true}}}""")]
    [InlineData("videos", """{"id":"item","model":"p/v","prompt":"Sunrise","startedAt":1760000000000,"status":"completed","videos":[{"type":"file","blob":"data:video/mp4;base64,AA=="},{"type":"url","url":"https://example.invalid/video"}]}""")]
    [InlineData("speech", """{"id":"item","title":"Greeting","model":"p/t","timestamp":"2025-10-09T08:53:20Z","format":"wav","audio":"data:audio/wav;base64,AA=="}""")]
    public async Task RoundTripsWithoutAnEnvelopeAndScopesEveryOperation(string kind, string body)
    {
        var store = new MemoryStore();
        await using var host = await TestHost.StartAsync(store);
        using var owner = host.Client();
        using var stranger = host.Client("bob");
        using var anonymous = host.Client(null);
        using var unmapped = host.Client("unmapped");
        var root = $"/v1/{kind}";
        var path = root + "/item";

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(root, Json(body))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await unmapped.PostAsync(root, Json(body))).StatusCode);
        var created = await owner.PostAsync(root, Json(body));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(path, created.Headers.Location?.OriginalString);
        Assert.Equal("no-store", created.Headers.CacheControl?.ToString());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), await Read(created)));
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsync(root, Json(body))).StatusCode);
        var summaries = await Read(await owner.GetAsync(root));
        var item = Assert.Single(summaries["items"]!.AsArray())!;
        Assert.Equal("item", item["id"]!.GetValue<string>());
        Assert.False(item.AsObject().ContainsKey("messages"));
        Assert.Empty((await Read(await stranger.GetAsync(root)))["items"]!.AsArray());
        Assert.Equal(0, store.Reads); // The normal listing does not download full documents.

        var full = await owner.GetAsync(path);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), await Read(full)));
        Assert.Equal(created.Headers.ETag, full.Headers.ETag);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PutAsync(path, Json(body))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.DeleteAsync(path)).StatusCode);

        var modified = JsonNode.Parse(body)!.AsObject();
        modified["futureField"] = "new";
        var replaced = await Send(owner, HttpMethod.Put, path, modified.ToJsonString(), full.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.NoContent, replaced.StatusCode);
        Assert.NotEqual(full.Headers.ETag, replaced.Headers.ETag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(owner, HttpMethod.Delete, path, null, full.Headers.ETag.Tag)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(owner, HttpMethod.Delete, path, null, replaced.Headers.ETag!.Tag)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task SearchAndPaginationAreBoundToTheAuthenticatedOwnerAndOperation()
    {
        await using var host = await TestHost.StartAsync(new MemoryStore());
        using var owner = host.Client();
        using var stranger = host.Client("bob");
        const string root = "/v1/conversations";
        await ExpectCreate(owner, root, """{"id":"a","messages":[]}""");
        await ExpectCreate(owner, root, """{"id":"b","messages":[{"id":"m","role":"user","parts":[{"type":"text","text":"A bright BLUE sky"}]}]}""");
        var page = await Read(await owner.GetAsync(root + "?limit=1"));
        var cursor = page["nextCursor"]!.GetValue<string>();
        Assert.Equal("a", page["items"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("b", (await Read(await owner.GetAsync(root + "?limit=1&cursor=" + cursor)))["items"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await stranger.GetAsync(root + "?cursor=" + cursor)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync("/v1/images?cursor=" + cursor)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync(root + "?cursor=not-a-token")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync(root + "?cursor=" + cursor + "tampered")).StatusCode);

        const string search = root + "/search?limit=1&query=blue%20sky";
        var empty = await Read(await owner.GetAsync(search));
        Assert.Empty(empty["items"]!.AsArray());
        var searchCursor = empty["nextCursor"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync(root + "/search?query=different&cursor=" + searchCursor)).StatusCode);
        var hit = (await Read(await owner.GetAsync(search + "&cursor=" + searchCursor)))["items"]![0]!;
        Assert.Equal("b", hit["conversationId"]!.GetValue<string>());
        Assert.Equal("m", hit["messageId"]!.GetValue<string>());
        Assert.Equal("A bright BLUE sky", hit["snippet"]!.GetValue<string>());
        Assert.Empty((await Read(await stranger.GetAsync(search)))["items"]!.AsArray());
    }

    [Fact]
    public async Task EmptyStoreMarkersEndPaginationAndPreviouslyIssuedEmptyCursorsAreRejected()
    {
        await using var host = await TestHost.StartAsync(new MemoryStore(terminalMarker: ""));
        using var client = host.Client();
        const string root = "/v1/conversations";
        await ExpectCreate(client, root, """{"id":"only","messages":[]}""");
        var page = await Read(await client.GetAsync(root));
        Assert.Single(page["items"]!.AsArray());
        Assert.Null(page["nextCursor"]);
        var search = await Read(await client.GetAsync(root + "/search?query=missing"));
        Assert.Empty(search["items"]!.AsArray());
        Assert.Null(search["nextCursor"]);

        var owner = ContentOwner.FromSubject("test", "alice");
        var oldCursor = host.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Streaik.Content.V1.Cursor", owner.Key, "conversations").Protect("");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(root + "?cursor=" + oldCursor)).StatusCode);
    }

    [Fact]
    public async Task GranularChangesRetryOnCasConflictAndPreserveUnknownParts()
    {
        var store = new MemoryStore();
        await using var host = await TestHost.StartAsync(store);
        using var client = host.Client();
        using var stranger = host.Client("bob");
        const string item = "/v1/conversations/thread";
        var initial = await ExpectCreate(client, "/v1/conversations", """{"id":"thread","messages":[],"feature":{"key":"value"}}""");

        // Both appends read the same version and reach their write before either commits.
        var rendezvous = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeCount = 0;
        store.BeforeConditionalWrite = () =>
        {
            if (Interlocked.Increment(ref writeCount) >= 2) rendezvous.TrySetResult();
            return rendezvous.Task.WaitAsync(TimeSpan.FromSeconds(10));
        };
        const string first = """{"id":"one","role":"assistant","parts":[{"type":"tool-future","state":"output-available","output":{"arbitrary":true}}],"metadata":{"timestamp":"2025-01-01T00:00:00Z"}}""";
        const string second = """{"id":"two","role":"user","parts":[{"type":"text","text":"Hello"}]}""";
        var writes = await Task.WhenAll(client.PostAsync(item + "/messages", Json(first)), client.PostAsync(item + "/messages", Json(second)));
        Assert.All(writes, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
        Assert.Equal(1, store.Conflicts);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync(item + "/messages", Json(first))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync(item + "/messages", Json(first))).StatusCode);
        var messagePath = item + "/messages/one";
        Assert.Equal(messagePath, writes[0].Headers.Location?.OriginalString);
        var read = await client.GetAsync(messagePath);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(first), await Read(read)));
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Send(client, HttpMethod.Patch, messagePath, """{"metadata":null}""", initial.Headers.ETag!.Tag)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Patch, messagePath, """{"metadata":null,"extra":"kept"}""", read.Headers.ETag!.Tag)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Patch, item, """{"metadata":{"name":"Renamed"}}""")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(item + "/messages/two")).StatusCode);
        var current = await Read(await client.GetAsync(item));
        var message = Assert.Single(current["messages"]!.AsArray())!;
        Assert.Null(message["metadata"]);
        Assert.Equal("kept", message["extra"]!.GetValue<string>());
        Assert.Equal("tool-future", message["parts"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("value", current["feature"]!["key"]!.GetValue<string>());
        Assert.Equal("Renamed", (await Read(await client.GetAsync("/v1/conversations")))["items"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ValidationRejectsAmbiguousJsonAndOversizedDocuments()
    {
        await using var host = await TestHost.StartAsync(new MemoryStore(), maxBytes: 256);
        using var client = host.Client();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/v1/images", Json("""{"id":"a","future":{"x":1,"x":2}}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/v1/images", Json("""{"id":"a/b"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.PostAsync("/v1/images", new StringContent("not JSON"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/v1/conversations", Json("""{"id":"search","messages":[]}"""))).StatusCode);
        await ExpectCreate(client, "/v1/conversations", """{"id":"chat","messages":[]}""");
        var attach = """{"id":"a","role":"user","parts":[{"type":"file","url":"aihappey-attachment:sha256:abc"}]}""";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/v1/conversations/chat/messages", Json(attach))).StatusCode);
        string BigMessage(string id) => $$"""{"id":"{{id}}","role":"user","parts":[{"type":"text","text":"{{new string('x', 110)}}"}]}""";
        await ExpectCreate(client, "/v1/conversations/chat/messages", BigMessage("a"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync("/v1/conversations/chat/messages", Json(BigMessage("b")))).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.PostAsync("/v1/images", Json(new string('x', 257)))).StatusCode);
    }

    [Fact]
    public async Task OpenApiAndScalarExposeTheVersionedBearerContract()
    {
        await using var host = await TestHost.StartAsync(new MemoryStore());
        using var client = host.Client(null);
        var doc = await Read(await client.GetAsync("/openapi/v1.json"));
        Assert.Equal("Streaik Content", doc["info"]!["title"]!.GetValue<string>());
        Assert.Equal("bearer", doc["components"]!["securitySchemes"]!["entraBearer"]!["scheme"]!.GetValue<string>());
        Assert.NotNull(doc["security"]![0]!["entraBearer"]);
        var paths = doc["paths"]!.AsObject();
        foreach (var kind in new[] { "conversations", "transcriptions", "images", "videos", "speech" })
        {
            Assert.NotNull(paths[$"/v1/{kind}"]!["get"]);
            var post = paths[$"/v1/{kind}"]!["post"]!;
            Assert.NotNull(post["requestBody"]!["content"]!["application/json"]!["example"]);
            Assert.NotNull(post["responses"]!["201"]!["headers"]!["ETag"]);
        }
        var append = paths["/v1/conversations/{id}/messages"]!["post"]!;
        Assert.Contains(append["parameters"]!.AsArray(), parameter => parameter?["name"]?.GetValue<string>() == "If-Match");
        var scalar = await client.GetStringAsync("/scalar/v1");
        Assert.Contains("scalar", scalar, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"url\":\"openapi/v1.json\"", scalar); // Scalar resolves it against the app base path.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/scalar/scalar.aspnetcore.js")).StatusCode);
    }

    internal static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    internal static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonNode.Parse(body)!;
    }

    internal static async Task<HttpResponseMessage> ExpectCreate(HttpClient client, string path, string body)
    {
        var response = await client.PostAsync(path, Json(body));
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return response;
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string? payload, string? etag = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = payload is null ? null : Json(payload) };
        if (etag is not null) request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }
}
