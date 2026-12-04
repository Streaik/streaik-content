# streaik-content

Optional, private persistence for conversations, transcriptions, images, videos and speech. The service stores the Vercel UI parts. It does not run models or fetch media URLs.

- **Content API** — list, read, save and delete records for the signed-in user
- **Conversations** — search conversation text and read or delete individual messages
- **Storage** — an Azure Blob implementation and a [Microsoft Entra sample](samples/Streaik.Content.AzureAuth/)

**Client:** [streaik-web](https://github.com/Streaik/streaik-web)
