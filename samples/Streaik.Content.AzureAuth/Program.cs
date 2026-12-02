using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Identity.Web;
using Streaik.Content;
using Streaik.Content.AzureAuth;
using Streaik.Content.AzureBlob;
using Streaik.Content.V1;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
var entra = config.GetSection("AzureAd");
if (!Guid.TryParseExact(entra["TenantId"], "D", out var tenantId) || tenantId == Guid.Empty
    || !Guid.TryParseExact(entra["ClientId"], "D", out var clientId) || clientId == Guid.Empty)
    throw new InvalidOperationException("Set AzureAd:TenantId and AzureAd:ClientId to single-tenant Entra application GUIDs.");

var scope = config["Content:DelegatedScope"] ?? "access_as_user";
if (string.IsNullOrWhiteSpace(scope) || scope.Any(char.IsWhiteSpace))
    throw new InvalidOperationException("Content:DelegatedScope must be one non-empty delegated scope name.");

var legacyCutover = config.GetValue<bool>("Storage:LegacyCutover");
if (legacyCutover && (!Guid.TryParseExact(config["Storage:LegacyTenantId"], "D", out var cutoverTenant) || cutoverTenant != tenantId))
    throw new InvalidOperationException("In cutover mode Storage:LegacyTenantId must explicitly match AzureAd:TenantId.");

var containerName = config["Storage:ContainerName"] ?? "streaik-content";
var legacyName = config["Storage:LegacyContainerName"] ?? "conversations";
if (legacyCutover && string.Equals(containerName, legacyName, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Streaik and legacy conversations must use different containers.");

var connection = config["Storage:ConnectionString"];
if (string.IsNullOrWhiteSpace(connection)) throw new InvalidOperationException("Set Storage:ConnectionString.");
var blobs = new BlobServiceClient(connection);
var content = blobs.GetBlobContainerClient(containerName);
var legacy = legacyCutover ? blobs.GetBlobContainerClient(legacyName) : null;
var maxBytes = config.GetValue("Content:MaxDocumentBytes", new ContentOptions().MaxDocumentBytes);

builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxBytes);
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddMicrosoftIdentityWebApi(entra);
builder.Services.AddSingleton(new EntraContentAccess(tenantId, scope, legacyCutover));
builder.Services.AddStreaikContent<EntraContentOwnerResolver>(options => options.MaxDocumentBytes = maxBytes);
builder.Services.AddSingleton(new AzureBlobContentStore(content, legacy));
builder.Services.AddSingleton<IContentStore>(s => s.GetRequiredService<AzureBlobContentStore>());
builder.Services.AddSingleton<ILegacyConversationAttachments>(s => s.GetRequiredService<AzureBlobContentStore>());
builder.Services.AddProblemDetails();
builder.Services.AddContentOpenApi();

var origins = config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
if (origins.Length > 0)
{
    builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins(origins)
        .AllowAnyHeader().WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")
        .WithExposedHeaders("WWW-Authenticate", "ETag", "Location")));
}

var app = builder.Build();
app.UseExceptionHandler();
if (origins.Length > 0) app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.MapStreaikContent();
if (config.GetValue("Documentation:Enabled", true)) app.MapContentReference();

// Verify the legacy target; never create it or silently start with a public container.
if (legacy is not null) await VerifyPrivateAsync(legacy);
await content.CreateIfNotExistsAsync(PublicAccessType.None);
await VerifyPrivateAsync(content);
await app.RunAsync();

static async Task VerifyPrivateAsync(BlobContainerClient container)
{
    var properties = await container.GetPropertiesAsync();
    if (properties.Value.PublicAccess != PublicAccessType.None)
        throw new InvalidOperationException($"Storage container '{container.Name}' must be private.");
}
