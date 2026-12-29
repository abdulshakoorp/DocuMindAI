# Prompt: import documents from cloud storage

Add cloud storage import to DocuMind AI. A signed-in user connects their OneDrive, Google Drive or Dropbox account,
browses its folders inside DocuMind, selects files and imports them into a knowledge base. An imported file is then
indexed, searched and cited exactly like an uploaded one. Adding another service later (Box, SharePoint, S3) must need
only one new adapter class, its options and its registration.

Read `README.md`, `docs/adr/0001-architecture.md` and the files named below before you change anything, and follow the
style of the existing code. The working tree may hold uncommitted changes that are not yours: keep them.

**Cloud import is an addition, not a replacement.** Uploading files from the computer, by drag and drop or by selecting
them, must keep working exactly as it does today, with or without a connected cloud account. Both options are visible
together on the knowledge base page, and one knowledge base can hold documents from both.

## What the user can do

1. **Settings, "Cloud storage" section.** One card per service: connect, see which account is connected and when,
   disconnect. A service without a client ID configured is shown as "Not set up", with a pointer to the README.
2. **Knowledge base page, "Import from cloud" next to the drop zone.** Choose a connected service, open folders, go back
   up, load more results, and select several files. Files DocuMind cannot read, or that exceed the size limit, are
   visible but disabled, with the reason.
3. **Import.** Each file shows its own progress and result, in the same list style as uploads. One failure does not stop
   the others. The selection limit is `Uploads:MaxFilesPerSelection`.
4. **Import the same cloud file again.** If it is unchanged in the cloud, say so and skip it. If it changed, add a new
   version to the existing document.

Access to the cloud account is read-only. DocuMind never writes to it.

## How it fits the existing code

- **Reuse `DocumentService.UploadAsync`.** It takes a stream and already does access checks, the size limit, content
  validation, hashing, duplicate detection, versioning (`replaceDocumentId`) and queueing. Do not write a second
  ingestion path and do not change the document processor.
- **Application project:** the port `ICloudStorageProvider` (build the authorization URL, exchange a code, refresh,
  revoke, get the account name, list a folder page, open a file as a stream), a `CloudConnectionService` for connections
  and tokens, and a `CloudImportService` for browsing and importing.
- **Infrastructure project:** one adapter per service in `Cloud/`, registered in `DependencyInjection.cs` the way
  `IDocumentFormatHandler` is. Use `HttpClient` against the REST APIs instead of adding three vendor SDKs.
- **Domain:** a `CloudConnection : OwnedEntity` (provider, account name, encrypted refresh token, granted scopes, last
  error), at most one per user and service. On `Document`, nullable source fields: provider, remote file ID, remote
  revision. Disconnecting keeps imported documents.
- **Web:** the OAuth start and callback are minimal API endpoints in `Endpoints/`, because a Blazor circuit cannot
  perform them. Browsing and importing can call the services from the component. Leaving the page may stop files that
  have not started; list that under "Known limitations".
- **Migration:** generate it with the pinned `dotnet-ef` tool into `Persistence/Migrations/Sqlite`. Startup applies it.
  `ArchitectureTests` expects exactly 11 owned entities, a maximum length on every string and no provider-specific
  types. Raise the count for the new entity; do not loosen the rules.

## Constraints that will break a naive version

- **The Content-Security-Policy blocks vendor file pickers** (Google Picker, Dropbox Chooser, the OneDrive picker), and
  `Cross-Origin-Opener-Policy: same-origin` breaks popup sign-in. Keep both headers as they are. Build the browser
  server-side and use a full-page redirect for sign-in.
- **`form-action 'self'` can block a form post that redirects to the service.** Start the connection with a GET link.
- **`SecretProtector` uses a purpose and an error message specific to API keys.** Give refresh tokens their own purpose.
  API keys that are already stored must still decrypt.
- **`EndpointPolicy` is bound to `Ai:AllowedHosts`.** Do not add storage hosts to that list, which decides who may receive
  AI keys and document text. Share the private-address check and give cloud storage its own host list.
- **Google Docs, Sheets and Slides have no file content to download.** Export Google Docs as `.docx` through
  `files.export`, which is limited to 10 MB. Show Sheets and Slides as unsupported. Exports may not be byte-identical
  each time, so detect changes by remote revision, not only by content hash.
- **Microsoft Graph answers `/content` with a 302** to a pre-authenticated URL on another host. Follow it without the
  bearer token, over HTTPS only, and only to allowed hosts.
- **Refresh tokens can be replaced on use** (Microsoft). Save the new one each time, and allow only one refresh at a time
  per connection.

## Services

| Service | Permissions | To get a refresh token |
|---|---|---|
| OneDrive (Microsoft Graph) | `Files.Read`, `User.Read`, `offline_access` | the `offline_access` scope |
| Google Drive | `drive.readonly`, plus what is needed to show the account's email address | `access_type=offline` and `prompt=consent` |
| Dropbox | `account_info.read`, `files.metadata.read`, `files.content.read` | `token_access_type=offline` |

Support personal and work Microsoft accounts, with a configurable tenant. Check endpoints, scopes, paging and
redirect URI rules against each vendor's current documentation rather than from memory.

## Security

- Use the authorization code flow with PKCE where the service supports it. `state` is random, single-use, expires
  within 10 minutes and is bound to the signed-in user and the service. The callback rejects a mismatch before it
  exchanges the code.
- Build the redirect URI from a configured public URL when there is one. Redirect only to local pages afterwards.
- Store only the refresh token, encrypted per owner. Keep access tokens in memory. Never put tokens, codes, client
  secrets, file names or pre-authenticated URLs in logs, error messages or the browser. Check that request logging does
  not record the callback's query string.
- Filter every query by owner. The server looks up a selected file's name, size and type again; it never trusts values
  sent by the browser.
- Apply rate limits to the new endpoints and to imports, and record connect, disconnect and import in `IAuditLog`.
- Disconnecting revokes the token where the service allows it, and always deletes the local copy, even if that fails.
- **This repository is public.** Client IDs and secrets come from user secrets or environment variables. Commit only
  empty placeholders.

## Failures to handle, each with a message that says what to do

Consent declined; access revoked or expired (mark the connection "Reconnect needed"); file deleted, moved or not
permitted; file too large or unsupported; rate limited (respect `Retry-After`); timeout; service unavailable; download
interrupted halfway (nothing may be left in storage).

## Configuration

Add a validated `CloudStorage` options section with a client ID and client secret per service, the Microsoft tenant, the
public URL and the allowed hosts. The app must start and work as it does today when none of it is set. Update
`appsettings.json`, `.env.example` and `docker-compose.yml`.

## Tests

Follow the existing pattern: no network and no real accounts. Run the adapters over HTTP against a fake storage server,
as is done for OpenAI. Cover at least:

- connecting: success, declined consent, and `state` that is wrong, expired, reused or belongs to another user;
- token refresh, a replaced refresh token, and revoked access;
- paging, nested folders, Google Docs export, and the Graph redirect without the bearer token;
- importing: success, duplicate, unchanged file, changed file as a new version, oversized file, wrong content, and one
  failure among several files;
- another user's connection and knowledge base cannot be used;
- tokens are encrypted in the database and absent from logs;
- uploading from the computer: the existing upload tests pass unchanged, and a knowledge base with both an uploaded and
  an imported document answers questions from each;
- the app without any cloud configuration.

## Documentation

Update the README: how to register an app with each service (exact redirect URIs and permissions), configuration, the
privacy section (it currently says nothing is sent anywhere except the AI provider and mail server), limitations and test
counts. State that `drive.readonly` is a restricted Google scope, so an app offered to the public needs Google's
verification, and that while a Google app's publishing status is "Testing", its refresh tokens expire after 7 days.

## Out of scope

Automatic or scheduled sync, importing whole folders, writing to cloud storage, public share links, shared team
connections, and new document formats.

## Order of work

1. The port, entity, migration, services and fake server, with OneDrive working end to end.
2. Google Drive, then Dropbox. If either needs changes outside its adapter, options and registration, fix the port.
3. The interface, documentation and remaining tests.

It is done when `dotnet build DocuMind.slnx` has no warnings, `dotnet test --solution DocuMind.slnx` passes, and you have
opened the app and completed connect, browse, import and ask-a-question against the fake server. Finish with a short
report that says what was not verified against the real services. Do not commit or push unless asked.
