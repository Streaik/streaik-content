using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

namespace Streaik.Content.AzureAuth;

public static class ContentOpenApi
{
    private const string Bearer = "entraBearer";

    public static IServiceCollection AddContentOpenApi(this IServiceCollection services) => services.AddOpenApi("v1", Configure);

    public static void MapContentReference(this WebApplication app)
    {
        app.MapOpenApi();
        app.MapScalarApiReference(options => options.AddDocument("v1", "Streaik Content V1",
            routePattern: "/openapi/v1.json", isDefault: true));
    }

    private static void Configure(OpenApiOptions options)
    {
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "Streaik Content";
            document.Info.Version = "v1";
            document.Info.Description = "Private persistence for existing virtual UI records. All operations are scoped to the current user. "
                + "Record and message IDs contain 1–160 ASCII letters, digits, underscores, or hyphens. "
                + "Conversation IDs cannot be 'search'. Records have no server-defined envelope.";
            document.Components ??= new();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes[Bearer] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT",
                Description = "An Entra delegated user access token issued for this application and containing the configured scope."
            };
            document.Security = [new() { [new OpenApiSecuritySchemeReference(Bearer, document)] = [] }];
            return Task.CompletedTask;
        });
        options.AddOperationTransformer((operation, context, _) =>
        {
            var method = context.Description.HttpMethod;
            var name = operation.OperationId;
            if (method is "PUT" or "PATCH" or "DELETE" || name == "AppendConversationMessage")
            {
                operation.Parameters ??= [];
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "If-Match", In = ParameterLocation.Header, Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                    Description = "Optional strong ETag from the latest read. A stale revision returns 412. Message operations use the parent conversation revision."
                });
            }
            if (operation.Responses is { } responses)
            {
                if (name?.StartsWith("Get", StringComparison.Ordinal) == true) AddHeader(responses, "200", "ETag", "Current document revision.");
                AddHeader(responses, "201", "Location", "URI of the created record or message.");
                AddHeader(responses, "201", "ETag", "Current document revision.");
                if (method is "PUT" or "PATCH" || name is "AppendConversationMessage" or "DeleteConversationMessage")
                    AddHeader(responses, "204", "ETag", "Current document revision.");
            }
            if (operation.RequestBody?.Content is { } content && content.ContainsKey("application/json")
                && Example(name, context.Description.RelativePath?.TrimStart('/')) is { } example)
            {
                content["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Description = "Existing virtual UI JSON; see the operation description and example."
                    },
                    Example = JsonNode.Parse(example)
                };
            }
            return Task.CompletedTask;
        });
    }

    private static void AddHeader(OpenApiResponses responses, string status, string header, string description)
    {
        if (responses.TryGetValue(status, out var response) && response is OpenApiResponse editable)
        {
            editable.Headers ??= new Dictionary<string, IOpenApiHeader>();
            editable.Headers[header] = new OpenApiHeader { Description = description, Schema = new OpenApiSchema { Type = JsonSchemaType.String } };
        }
    }

    private static string? Example(string? operation, string? path) => operation switch
    {
        "PatchConversationMetadata" => """{"metadata":{"name":"Ideas","pinned":true}}""",
        "PatchConversationMessage" => """{"parts":[{"type":"text","text":"Updated answer"}]}""",
        "AppendConversationMessage" => """{"id":"m2","role":"assistant","parts":[{"type":"text","text":"Hello"}]}""",
        _ when path?.StartsWith("v1/conversations", StringComparison.Ordinal) == true =>
            """{"id":"example","messages":[{"id":"m1","role":"user","parts":[{"type":"text","text":"Hello"}]}],"metadata":{"name":"Ideas"}}""",
        _ when path?.StartsWith("v1/transcriptions", StringComparison.Ordinal) == true =>
            """{"id":"example","name":"Notes","model":"provider/model","timestamp":1760000000000,"transcript":{"text":"Hello","segments":[]}}""",
        _ when path?.StartsWith("v1/images", StringComparison.Ordinal) == true =>
            """{"id":"example","imageResponse":{"images":["data:image/gif;base64,R0lGODlhAQABAAAAACwAAAAAAQABAAA="],"warnings":[],"responses":[]}}""",
        _ when path?.StartsWith("v1/videos", StringComparison.Ordinal) == true =>
            """{"id":"example","model":"provider/model","prompt":"Sunrise","startedAt":1760000000000,"status":"pending","operation":"example-operation"}""",
        _ when path?.StartsWith("v1/speech", StringComparison.Ordinal) == true =>
            """{"id":"example","title":"Greeting","model":"provider/model","timestamp":"2025-10-09T08:53:20Z","format":"wav","audio":"data:audio/wav;base64,UklGRg=="}""",
        _ => null
    };
}
