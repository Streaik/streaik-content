using System.Net;
using System.Text;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.WebUtilities;
using Streaik.Content.AzureBlob;
using Xunit;
using static Streaik.Content.Tests.ContentApiTests;

namespace Streaik.Content.Tests;

public sealed class AzureBlobPaginationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AzureEmptyNextMarkerDoesNotProduceAnApiCursor(int conversationCount)
    {
        const string nextMarker = "opaque +/=";
        const string root = "/v1/conversations?limit=1";
        var owner = ContentOwner.FromSubject("test", "alice");
        var prefix = $"conversations/{owner.Key}/";
        var requestedMarkers = new List<string>();
        using var http = new HttpClient(new ListBlobsHandler(request =>
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            Assert.Equal("list", query["comp"].ToString());
            Assert.Equal(prefix, query["prefix"].ToString());
            Assert.Equal("/", query["delimiter"].ToString());
            var marker = query.GetValueOrDefault("marker").ToString();
            requestedMarkers.Add(marker);
            var id = marker switch
            {
                "" => conversationCount == 0 ? null : "a",
                nextMarker when conversationCount == 2 => "b",
                _ => throw new InvalidOperationException("Unexpected Azure continuation marker.")
            };
            var blob = id is null ? "" : $"""
                <Blob><Name>{prefix}{id}.json</Name><Properties>
                  <Last-Modified>Thu, 20 Nov 2025 10:00:00 GMT</Last-Modified><Etag>0x123</Etag>
                </Properties><Metadata>
                  <aihname>SGVsbG8</aihname><aihmessagecount>0</aihmessagecount><aihactivityat>2025-11-20T10:00:00Z</aihactivityat>
                </Metadata></Blob>
                """;
            var continuation = conversationCount == 2 && marker == "" ? nextMarker : "";
            return $"""
                <EnumerationResults><Blobs>{blob}</Blobs><NextMarker>{continuation}</NextMarker></EnumerationResults>
                """;
        }));
        var container = new BlobContainerClient(new Uri("https://storage.example.test/content"),
            new BlobClientOptions { Transport = new HttpClientTransport(http) });
        var store = new AzureBlobContentStore(container);
        var storagePage = await store.ListAsync(owner, ContentKind.Conversations, 1,
            conversationCount == 2 ? nextMarker : null, CancellationToken.None);
        Assert.Null(storagePage.Continuation);
        requestedMarkers.Clear();
        await using var host = await TestHost.StartAsync(store);
        using var client = host.Client();

        var page = await Read(await client.GetAsync(root));
        if (conversationCount == 0) Assert.Empty(page["items"]!.AsArray());
        else Assert.Equal("a", Assert.Single(page["items"]!.AsArray())!["id"]!.GetValue<string>());
        if (conversationCount == 2)
        {
            var cursor = page["nextCursor"]!.GetValue<string>();
            page = await Read(await client.GetAsync(root + "&cursor=" + cursor));
            Assert.Equal("b", Assert.Single(page["items"]!.AsArray())!["id"]!.GetValue<string>());
        }
        Assert.Null(page["nextCursor"]);
        Assert.Equal(conversationCount == 2 ? ["", nextMarker] : [""], requestedMarkers);
    }

    private sealed class ListBlobsHandler(Func<HttpRequestMessage, string> list) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(list(request), Encoding.UTF8, "application/xml")
            });
    }
}
