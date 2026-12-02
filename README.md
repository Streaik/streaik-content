# Streaik Content

Optional, private persistence for conversations, transcriptions, images, videos, and speech. The service stores the UI records Streaik already uses; it does not run models, fetch media URLs, or require a change to either client in this release.

## Layout

- [`Streaik.Content`](src/Streaik.Content/Streaik.Content.csproj): ASP.NET Core V1 endpoints and provider-neutral owner and storage interfaces.
- [`Streaik.Content.AzureBlob`](src/Streaik.Content.AzureBlob/Streaik.Content.AzureBlob.csproj): Azure Blob persistence with conditional writes.
- [`Streaik.Content.AzureAuth`](samples/Streaik.Content.AzureAuth/Streaik.Content.AzureAuth.csproj): the runnable Microsoft Entra ID sample, with one V1 OpenAPI document and Scalar reference.
- [`Streaik.Content.Tests`](tests/Streaik.Content.Tests/Streaik.Content.Tests.csproj): HTTP contract, concurrency, owner isolation, and compatibility tests.

## V1 API

The sample serves the OpenAPI document at `/openapi/v1.json` and Scalar at `/scalar/v1`. The data routes require a delegated Entra bearer token in this sample. The owner always comes from the validated identity; there is no owner parameter, default user namespace, sharing, or public content route.

| Collection | Existing JSON record |
| --- | --- |
| `/v1/conversations` | `{ id, messages, metadata? }`, with Vercel UI messages inside `messages` |
| `/v1/transcriptions` | Saved transcript, including optional input audio |
| `/v1/images` | `{ id, imageResponse }`, including the existing inline image strings |
| `/v1/videos` | Saved video job, whether pending, completed, or failed |
| `/v1/speech` | Saved speech clip |

Send the record as JSON without an envelope. The service keeps unknown fields, message parts, and metadata. When a browser record contains a `Blob`, send a data URI in the same field: `audio` for speech or a saved transcript, and `videos[].blob` for a saved video file. Existing media URLs are stored as supplied; the backend does not fetch them or renew links. IDs are case-sensitive and use 1–160 ASCII letters, digits, underscores, or hyphens. `search` is reserved for conversation IDs.

| Method | Behavior |
| --- | --- |
| `GET` collection | Paged lightweight summaries: `{ items, nextCursor }`. Most recent timestamps are included, but the storage order is by blob name, not by time. Default `limit=25`, max 100. Pass `nextCursor` back as `cursor`, even after an empty page, until it is null. |
| `POST` collection | Create a record with a caller-generated ID. Returns `201` with `Location` and `ETag`, or `409` if the ID already exists for that owner and collection. |
| `GET` collection `/{id}` | Return the full document and `ETag`, or `404` if it does not exist for the current user. |
| `PUT` collection `/{id}` | Replace an existing record. The body ID must match. Returns `204` and the new `ETag`. |
| `DELETE` collection `/{id}` | Delete the current user's record. Returns `204` or `404`. |

Conversation-only operations:

| Method and path | Behavior |
| --- | --- |
| `GET /v1/conversations/search?query=...` | Scan a bounded page (up to 20 blob entries). Return the first matching text part per conversation, with a snippet and message/part offsets. All query words must occur in the same text part. Search is unindexed; follow `nextCursor` even when there are no hits on a page. |
| `PATCH /v1/conversations/{id}` | Replace just the conversation metadata. Send `{ "metadata": { ... } }` or `{ "metadata": null }`. |
| `POST /v1/conversations/{id}/messages` | Append a single Vercel UI message. Returns `201` with a message location, or `204` for an already-present message ID. |
| `GET /v1/conversations/{id}/messages/{messageId}` | Read one message, with the parent conversation ETag. |
| `PATCH /v1/conversations/{id}/messages/{messageId}` | Replace only the supplied top-level message fields. Omit unchanged fields. The message ID cannot be patched. |
| `DELETE /v1/conversations/{id}/messages/{messageId}` | Delete one message without resending the conversation. |

Use optional `If-Match` with the current strong ETag on replacements, deletions and conversation mutations if the edit depends on the exact revision. A stale tag returns `412`. Without it, granular writes reapply changes against the latest revision for a bounded number of retries; an unresolved race returns `409`. A generated message ID is the idempotency key for appends without `If-Match`. Granular writes save client bandwidth; the server still rewrites one JSON blob. Requests and resulting stored documents are each capped at 128 MiB by default; configure `Content:MaxDocumentBytes` and any reverse proxy limits for your deployment.

## Run the Azure sample

Install the .NET 11 SDK. In a single-tenant Entra app registration, expose a delegated scope (the sample defaults to `access_as_user`) and request tokens for that API from your calling application. The sample requires the scope and a valid user object ID from the configured tenant; app-only tokens are not accepted.

From this repository, configure the sample with environment variables (`AzureAd__TenantId`, `AzureAd__ClientId`, `Storage__ConnectionString`) or local user secrets:

```text
dotnet user-secrets set --project samples/Streaik.Content.AzureAuth "AzureAd:TenantId" "<tenant GUID>"
dotnet user-secrets set --project samples/Streaik.Content.AzureAuth "AzureAd:ClientId" "<API app GUID>"
dotnet user-secrets set --project samples/Streaik.Content.AzureAuth "Storage:ConnectionString" "<private storage account connection string>"
dotnet run --project samples/Streaik.Content.AzureAuth
```

The sample creates the private `streaik-content` container if necessary. To call it cross-origin, configure `Cors:AllowedOrigins` with the exact client origins. Set `Documentation:Enabled` to `false` to disable the documentation routes. On multiple instances, share an ASP.NET Core Data Protection key ring and application identity so that opaque cursors issued by one instance work on another.

A host using another authentication provider registers its own implementation of [`IContentOwnerResolver`](src/Streaik.Content/ContentOwner.cs:30). Map the **validated** identity to a stable account key and use an authority namespace that cannot collide with other providers. With future email-based sign-in, use an immutable account ID, not the email address. Authentication and account linking are host responsibilities, not storage formats.

### Opt-in AIHappey cutover

By default all records live in the separate Streaik container under `<collection>/<stable-owner-key>/<id>.json`. To open an existing AIHappey conversation container in the **same storage account**:

1. Confirm that all legacy owner prefixes belong to the single tenant configured in the new host. The old layout records the object ID but not the tenant; do not use cutover for a container that served multiple tenants. Back up the container, then stop the old writer before enabling cutover. This is not a dual-write or merge mode.
2. Set `Storage:LegacyCutover` to `true` and `Storage:LegacyTenantId` to the same GUID as `AzureAd:TenantId`. `Storage:LegacyContainerName` defaults to `conversations`. The container must already exist and be private.
3. Conversation reads and writes now use the original `<oid>/<id>.json` keys. Existing `<oid>/<id>/attachments/<sha256>` files are returned as data URIs on reads after verifying their hashes. Listings and search do not hydrate files. New data URIs are stored inline; reads do not migrate or rewrite the old blobs. Deleting a conversation also removes its legacy attachment sidecars. Azure retention, snapshots, or versioning policies can still retain deleted data.

Cutover does **not** expose the old `default/` namespace, user-memory blobs, or other users' records. The other four collections stay in the Streaik container. Enabling cutover changes which conversation container is used; any conversations already created in isolated mode remain there and are not copied.

## Verify

Run `dotnet test` from the repository root. The standard suite does not need cloud resources. To include the Azure Blob integration test, run Azurite locally and set `STREAIK_CONTENT_TEST_STORAGE=UseDevelopmentStorage=true`. The test creates and deletes two uniquely named containers; alternatively use a disposable test account. With current Azure SDKs, Azurite may need `--skipApiVersionCheck`.
