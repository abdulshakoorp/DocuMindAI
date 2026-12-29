# DocuMind AI

A personal document knowledge assistant. Upload PDF, Word, text and Markdown files from your computer, or import them
from OneDrive, Google Drive, Dropbox or a web address, then ask questions in a
ChatGPT-style interface. Answers are streamed, grounded in your documents, and every claim links to the passage it
came from. If your documents do not cover a question, DocuMind says so instead of guessing.

- **Stack:** .NET 10 (LTS), ASP.NET Core, Blazor Web App, EF Core, SQL Server 2025 (data and vectors), ASP.NET Core Identity, Serilog.
- **Runs as:** one process, one database and one data folder. The only other service is an AI provider.
- **Without SQL Server:** set one option to use a SQLite file with [sqlite-vec](https://github.com/asg017/sqlite-vec) instead. Docker does this by default.

Design decisions and their reasons are in [docs/adr/0001-architecture.md](docs/adr/0001-architecture.md). If you are learning how AI applications work, start with the [learning guide](docs/learning-guide.md), which explains every idea in this project and where it lives in the code.

## Contents

1. [Quick start](#quick-start)
2. [Try it without an API key](#try-it-without-an-api-key)
3. [What you need to provision](#what-you-need-to-provision)
4. [Configuration](#configuration)
5. [How it works](#how-it-works)
6. [Privacy and where your data lives](#privacy-and-where-your-data-lives)
7. [Security choices](#security-choices)
8. [Scale: the vector search ceiling](#scale-the-vector-search-ceiling)
9. [Docker](#docker), and [hosting in IIS](docs/hosting-iis.md)
10. [Tests](#tests)
11. [Architecture notes](#architecture-notes)
12. [Known limitations](#known-limitations)
13. [Appendix: Moving from SQLite to SQL Server](#appendix-moving-from-sqlite-to-sql-server)

## Quick start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and **SQL Server 2025** or later (the free
Developer and Express editions are enough) or Azure SQL. Earlier versions have no `vector` type.

Tell the app which server to use. The setting is kept in user secrets, outside the repository. Change `localhost` to
`localhost\<instance>` for a named instance:

```powershell
dotnet user-secrets set "Database:ConnectionString" "Server=localhost;Database=DocuMind;Integrated Security=true;TrustServerCertificate=true" --project src/DocuMind.Web
```

**No SQL Server?** Use SQLite, which needs no connection string (Windows x64, Linux x64/arm64 with glibc, macOS):

```powershell
dotnet user-secrets set "Database:Provider" "Sqlite" --project src/DocuMind.Web
```

Then start the app:

```powershell
dotnet run --project src/DocuMind.Web
```

Open <http://localhost:5217>, then:

1. **Create an account.** Passwords need at least 12 characters.
2. **Settings → Add provider.** Choose OpenAI, paste your API key, keep or change the models
   (`gpt-4o-mini` and `text-embedding-3-small` are the defaults), save, and press **Test connection**.
   The embedding model is optional; see [Keyword-only mode](#keyword-only-mode).
3. **Document library → New knowledge base**, then drop files onto it. Processing runs in the background and the
   page shows its progress.
4. **New chat**, and ask a question. Click a citation to see the passage.

The database is created and migrated on first start. Uploaded files, encryption keys and logs go to
`src/DocuMind.Web/App_Data` (ignored by git).

### Sample data (optional)

In Development the app can create a demo account with the files in [samples/](samples). It does so only when you
supply a password from outside source control, so no credential is ever committed:

```powershell
dotnet user-secrets set "Seed:DemoPassword" "<a password of 12+ characters>" --project src/DocuMind.Web
```

The account is `demo@documind.local`. Its documents are indexed for keyword search only until that account has an
embedding model; add a provider in Settings, then press **Reprocess** to add search by meaning. `samples/vendor-note-untrusted.txt` contains a deliberate prompt
injection, for trying the defences described [below](#grounding-rules).

## Try it without an API key

`tests/DocuMind.FakeOpenAI` is a small stand-in for the OpenAI API, used by the tests. It produces deterministic
embeddings and answers by quoting the best matching sentence, so the whole flow can be exercised offline.
It is a test tool, not a language model.

```powershell
dotnet run --project tests/DocuMind.FakeOpenAI
```

```powershell
$env:Ai__TrustedPrivateHosts__0 = "localhost:5099"; dotnet run --project src/DocuMind.Web
```

In Settings add a provider of type **OpenAI-compatible** with endpoint `http://localhost:5099/v1`, any API key,
chat model `fake-chat` and embedding model `fake-embedding`.

The same mechanism connects a real local model server (Ollama, LM Studio, vLLM). `Ai:TrustedPrivateHosts` is the
explicit opt-in that allows a private address and plain HTTP; see [Security choices](#security-choices).

## What you need to provision

| Service | Required | Notes |
|---|---|---|
| An AI provider account and API key | Yes | OpenAI, Azure OpenAI, or any OpenAI-compatible endpoint. Needs a chat model; an embedding model is recommended but optional, and may come from a different provider. Each user enters their own key in the app. |
| SQL Server 2025 or Azure SQL | Unless you use SQLite | Holds all data and vectors. The account needs permission to create the database, or to create tables in an existing one. |
| A folder or volume for data | Yes | Created automatically. Holds uploaded files and encryption keys (and the database, with SQLite). Back it up **together with the database**. |
| A TLS reverse proxy | Only if reachable from other machines | The app speaks HTTP and expects HTTPS to be terminated in front of it. |
| An app registration at OneDrive, Google Drive or Dropbox | Only to import from that service | Free. See [Cloud storage](#cloud-storage). |
| A PFX certificate | Recommended on Linux/Docker | Encrypts the key ring at rest. See [Security choices](#security-choices). |

No queue, cache, search service or separate vector database is needed.

## Configuration

Settings come from `appsettings.json`, then environment variables (`Section__Key`), then user secrets in
Development. **AI keys are not configuration**: they are entered in the app and stored encrypted.

| Setting | Default | Meaning |
|---|---|---|
| `Storage:RootPath` | `App_Data` | Folder for uploads, key ring and logs, and for the database file with SQLite. |
| `Database:Provider` | `SqlServer` | `SqlServer` or `Sqlite`. Data and vectors are always in the same database. |
| `Database:ConnectionString` | *(none)* | Required for SQL Server; must name a database. Keep it out of `appsettings.json` if it contains a password. Optional for SQLite, where it defaults to a file in the storage root. |
| `Auth:AllowRegistration` | `true` | Set to `false` once your account exists, if others can reach the app. |
| `Email:Delivery` | `File` | How password reset messages are delivered. `File` saves them in the `outbox` folder; `Smtp` sends them. See [Forgotten passwords](#forgotten-passwords). |
| `Email:PublicUrl` | *(the address of the request)* | The address people open the app at. Reset links start with it. Required for `Smtp`. |
| `Email:From` | *(none)* | Sender address. Required for `Smtp`. |
| `Email:Smtp:Host` / `Port` / `Security` | *(none)* / `587` / `StartTls` | Mail server. `Security` is `StartTls`, `SslOnConnect` or `None`. |
| `Email:Smtp:Username` / `Password` | *(none)* | Mail server sign-in. Keep the password in user secrets or an environment variable. |
| `Uploads:MaxFileSizeMb` | `100` | Largest accepted file. In IIS, raise `maxAllowedContentLength` in `src/DocuMind.Web/web.config` as well. |
| `Uploads:MaxFilesPerSelection` | `20` | Files per drop, and per import from cloud storage. |
| `Processing:RunInWebProcess` | `true` | `false` when the separate worker processes documents. |
| `Processing:MaxConcurrency` | `2` | Documents processed at once. |
| `Processing:MaxAttempts` | `4` | Tries per job before it fails for good. |
| `Processing:BatchSize` | `100` | Chunks embedded and written per transaction. |
| `Rag:TopK` | `8` | Passages given to the model. Also a per-user preference. |
| `Rag:ContextTokenBudget` | `6000` | Token limit for those passages. |
| `Rag:HistoryTokenBudget` | `2000` | Token limit for earlier turns of the conversation. |
| `Rag:MinSimilarity` | `0.2` | Vector matches below this are ignored. |
| `Rag:ChunkSizeTokens` / `ChunkOverlapTokens` | `500` / `75` | Chunking. Changing them affects newly processed documents. |
| `Rag:RewriteFollowUps` | `true` | Rewrite follow-up questions into standalone search queries. |
| `Rag:RewriteTimeoutSeconds` | `5` | Longest wait for that. After it, the previous and the new question are searched as they are. |
| `Rag:RequireCitations` | `true` | Replace uncited answers with the "not found" reply. |
| `Rag:MaxQuestionsPerMinute` | `20` | Per user. |
| `VectorStore:WarnAtChunkCount` | `50000` | Log a warning above this many vectors. |
| `Ai:AllowedHosts` | OpenAI, Azure OpenAI, DeepSeek and Google Gemini hosts | Hosts that may receive keys and document text. A configured list replaces the default. |
| `Ai:TrustedPrivateHosts` | *(empty)* | `host:port` entries allowed to be private addresses and plain HTTP. |
| `Ai:TimeoutSeconds` / `Ai:MaxRetries` | `100` / `2` | Per provider call. |
| `CloudStorage:{service}:ClientId` / `ClientSecret` | *(none)* | App registration for `OneDrive`, `GoogleDrive` or `Dropbox`. Without both, the service is off. Keep the secret in user secrets or an environment variable. |
| `CloudStorage:OneDrive:Tenant` | `common` | Who may connect: `common` (work and personal accounts), `organizations`, `consumers` or a tenant ID. |
| `CloudStorage:PublicUrl` | *(the address of the request)* | The address people open the app at. The services send users back to it after sign-in. |
| `CloudStorage:AllowedHosts` | Microsoft, Google and Dropbox storage hosts | Hosts the app may contact for cloud storage. Separate from `Ai:AllowedHosts`. A configured list replaces the default. |
| `CloudStorage:TimeoutSeconds` | `60` | Longest wait for an answer, and for the next piece of a file. |
| `CloudStorage:TestServer` | *(none)* | Replaces the real services with a stand-in on this machine. For tests only. |
| `LinkImport:Enabled` | `true` | Offer **Import from link**. |
| `LinkImport:AllowedHosts` | *(empty: every public website)* | Websites that links may lead to, as `host` or `*.host`. |
| `LinkImport:TrustedPrivateHosts` | *(empty)* | `host:port` entries that may be private addresses and plain HTTP, such as an intranet file server. Every user can then download from them. |
| `LinkImport:TimeoutSeconds` | `60` | Longest wait for an answer, and for the next piece of a file. |
| `Uploads:MaxCloudImportsPerMinute` | `60` | Files imported from cloud storage and links, per user. |
| `RateLimits:*` | `600` / `10` / `60` | Requests, sign-in attempts and uploads per minute, per client. |
| `Pricing:Models:{model}` | A few OpenAI models | USD per million tokens, for the cost estimate. Prices change; edit them here. |
| `KeyProtection:CertificatePath` / `CertificatePassword` | *(none)* | PFX that encrypts the key ring. |
| `Seed:Enabled` / `Seed:DemoPassword` | Development only / *(none)* | Sample data. |
| `ASPNETCORE_FORWARDEDHEADERS_ENABLED` | `false` | `true` behind a reverse proxy you control. |

For Docker, `.env.example` lists the variables `docker-compose.yml` reads.

### Forgotten passwords

The sign-in page has a **Forgot your password?** link. It asks for the account's email address and creates a
message with a link for choosing a new password. The link works once and expires after 60 minutes.

**Without a mail server (the default).** The message is saved as a text file in the `outbox` folder of the data
folder (`src/DocuMind.Web/App_Data/outbox/` when run from source, `/data/outbox/` in Docker). Open the newest
file, copy the link into the browser and choose a new password. Only someone with access to the machine's data
folder can read it. Files older than a day are removed.

**With a mail server.** The message is sent to the account's email address:

```powershell
dotnet user-secrets set "Email:Delivery" "Smtp" --project src/DocuMind.Web
dotnet user-secrets set "Email:PublicUrl" "https://docs.example.com" --project src/DocuMind.Web
dotnet user-secrets set "Email:From" "DocuMind <no-reply@example.com>" --project src/DocuMind.Web
dotnet user-secrets set "Email:Smtp:Host" "smtp.example.com" --project src/DocuMind.Web
dotnet user-secrets set "Email:Smtp:Username" "<mail user>" --project src/DocuMind.Web
dotnet user-secrets set "Email:Smtp:Password" "<mail password>" --project src/DocuMind.Web
```

Outside Development, set the same values as environment variables (`Email__Smtp__Host` and so on). The app refuses
to start when the SMTP settings are incomplete, so a mistake shows up at once and not on the day a password is
forgotten. A failed delivery is written to the log; the page shows the same text either way.

### Cloud storage

Documents can come from your computer, from cloud storage, or both, in the same knowledge base. Uploading from the
computer needs none of the following.

An administrator registers DocuMind once with each service that should be available. After that, each user presses
**Connect** under **Settings → Cloud storage**, signs in at the service, and selects **Import from cloud** in a
knowledge base. DocuMind asks for read access only and copies only the files the user selects.

The redirect address must be registered exactly as shown. Replace `http://localhost:5217` with the address people
use, for example `http://localhost:8080` for Docker or `https://docs.example.com` for a server. The services accept
plain HTTP only for `localhost`. Behind a reverse proxy, also set `CloudStorage:PublicUrl`.

**OneDrive** (personal and work accounts), in the [Microsoft Entra admin center](https://entra.microsoft.com):

1. **App registrations → New registration.** For the account types, choose any organizational directory and personal
   Microsoft accounts. Another choice needs a matching `CloudStorage:OneDrive:Tenant`.
2. Add a redirect URI of type **Web**: `http://localhost:5217/cloud-storage/onedrive/callback`
3. **API permissions:** the delegated Microsoft Graph permissions `Files.Read`, `User.Read` and `offline_access`.
4. **Certificates & secrets → New client secret.** Copy its *value*, not its ID, and note when it expires.

```powershell
dotnet user-secrets set "CloudStorage:OneDrive:ClientId" "<application (client) ID>" --project src/DocuMind.Web
dotnet user-secrets set "CloudStorage:OneDrive:ClientSecret" "<secret value>" --project src/DocuMind.Web
```

**Google Drive**, in the [Google Cloud console](https://console.cloud.google.com):

1. Create a project and enable the **Google Drive API**.
2. Set up the OAuth consent screen with the scope `https://www.googleapis.com/auth/drive.readonly`, and add yourself as a test user.
3. Create an OAuth client of type **Web application** with the redirect URI `http://localhost:5217/cloud-storage/googledrive/callback`

```powershell
dotnet user-secrets set "CloudStorage:GoogleDrive:ClientId" "<client ID>" --project src/DocuMind.Web
dotnet user-secrets set "CloudStorage:GoogleDrive:ClientSecret" "<client secret>" --project src/DocuMind.Web
```

While the consent screen is in **Testing**, only listed test users can connect, and Google ends each connection after
7 days, so users have to reconnect. `drive.readonly` is a *restricted* scope: opening the app to the public needs
Google's verification.

**Dropbox**, in the [App Console](https://www.dropbox.com/developers/apps):

1. **Create app** with scoped access and access type **Full Dropbox**.
2. **Permissions:** `account_info.read`, `files.metadata.read` and `files.content.read`. Save them before anyone connects.
3. **Redirect URI:** `http://localhost:5217/cloud-storage/dropbox/callback`

```powershell
dotnet user-secrets set "CloudStorage:Dropbox:ClientId" "<app key>" --project src/DocuMind.Web
dotnet user-secrets set "CloudStorage:Dropbox:ClientSecret" "<app secret>" --project src/DocuMind.Web
```

Restart the app after changing these settings. Outside Development, set them as environment variables
(`CloudStorage__OneDrive__ClientId` and so on), or in `.env` for Docker. For a Windows server, follow
[Hosting DocuMind in IIS](docs/hosting-iis.md).

**What to expect when importing**

- The same types and size limit apply as for uploads. Files that cannot be imported are shown with the reason.
- Google Docs are imported as Word files. Google Sheets and Slides cannot be imported.
- Importing a file again skips it when it has not changed, and adds a new version when it has. Nothing is updated by itself.
- One file that fails does not stop the others.

**Trying it without an account.** `tests/DocuMind.FakeCloud` imitates all three services with the files in `samples/`:

```powershell
dotnet run --project tests/DocuMind.FakeCloud
```

```powershell
$env:CloudStorage__TestServer = "http://localhost:5098"; $env:CloudStorage__OneDrive__ClientId = "test-client"; $env:CloudStorage__OneDrive__ClientSecret = "test-secret"; dotnet run --project src/DocuMind.Web
```

### Import from link

**Import from link** downloads files from web addresses, such as `https://www.example.com/files/report.pdf`. It needs no
registration. Each address must open the file itself without signing in. Importing the same address again adds a new
version if the file has changed.

Sharing links from OneDrive, SharePoint and Google Drive are refused, because they open a page and not the file, and
Microsoft offers no supported way for a server to download them without signing in. Use **Import from cloud**, or
download the file and upload it.

## How it works

### Processing a document

```
upload → validate → store file → queue job → extract text → chunk → embed → store chunks + vectors → Ready
```

1. **Upload** streams the file to disk; it is never held in memory. The type is checked by extension *and* content,
   and a SHA-256 hash detects duplicates within a knowledge base.
2. **A job** is written to the `DocumentProcessingJobs` table. That table is the queue, so jobs survive restarts.
3. **Extraction** keeps page numbers (PDF) and heading paths (Word, Markdown) for citations.
4. **Chunking** splits on headings and paragraphs into pieces of about 500 tokens with a 75-token overlap.
5. **Embedding** goes to the provider in batches, outside any database transaction. It is skipped when no embedding
   model is configured ([Keyword-only mode](#keyword-only-mode)).
6. **Storing** writes chunks and vectors 100 at a time. The new index becomes visible in one final step, so
   reprocessing or replacing a document leaves the old version searchable until the new one is complete.

Timeouts, rate limits and server errors are retried with exponential backoff. Corrupt files and rejected keys fail
at once with a message on the document. A worker that crashes loses its lease, and the job is picked up again.

### Answering a question

1. A follow-up such as "and for contractors?" is first rewritten into a standalone search query using the conversation.
2. **Hybrid retrieval:** a vector search and a keyword search (BM25) run over the selected knowledge bases, and their
   rankings are merged with Reciprocal Rank Fusion. Both are filtered by owner inside the query.
3. The best passages that fit `Rag:TopK` and the token budget are numbered and sent to the model with the question
   and recent history.
4. The answer streams to the browser. Citations `[n]` are checked against the passages that were actually sent.

### Keyword-only mode

The embedding model is optional. Some providers, such as DeepSeek, offer chat models only. When no embedding
model is configured:

- Documents are chunked and stored as usual, but no vectors are created and nothing is sent to a provider during
  indexing. The document list shows **Keyword search only**.
- Questions are answered from the keyword search alone. A passage is found when it shares words with the question,
  so *"How much leave do I get?"* can miss a passage that says *"annual holiday entitlement"*. Use the words your
  documents use.
- Grounding, citations and the "not found" reply work exactly as before.

To add search by meaning later, configure an embedding model and press **Reprocess** on each document. Until
then, documents without vectors are still found by their keywords. Embeddings and chat may use different providers.

### Grounding rules

- **Nothing relevant found:** the reply is exactly *"I couldn't find sufficient information in the uploaded
  documentation."* and the model is not called.
- **Documents are untrusted.** Passages travel in a separate message, wrapped in boundary markers that are random
  for each request, and the system prompt declares them to be data. The model has no tools.
- **Citations cannot be invented.** A citation survives only if its number matches a passage that was supplied. The
  file name, page and section come from the database, never from the model's text.
- **Uncited answers are replaced** with the "not found" reply when general knowledge is off. An injected instruction
  that makes the model abandon the documents therefore produces no answer rather than a wrong one.
- **Allow general knowledge** (a checkbox by the question box) lets the model answer beyond the documents. Such
  answers are labelled as not coming from your documents.
- Answers are rendered from Markdown with raw HTML disabled, then sanitised against an allow-list. Links to other
  sites are shown as plain text with their real address, so a document cannot plant a clickable link in an answer.

### Usage and cost

Every provider call records its task, model and token counts. The **Usage** page totals them per day, task and
model. Cost is an *estimate* from `Pricing:Models`; models without a configured price are counted and marked
"No price" rather than guessed.

## Privacy and where your data lives

Everything is in your SQL Server database and under `Storage:RootPath` (`App_Data`, or the `/data` volume in Docker).
With SQLite the database is the file `documind.db` in that folder. Nothing is sent anywhere except to the AI provider you configure, to the
cloud storage services you connect, to websites whose links you import and, if you set up SMTP, password reset messages to your mail server.

| Data | Location |
|---|---|
| Source files | `files/{user}/{document}/{version}`. Stored names are GUIDs; the original name is in the database. |
| Extracted text and chunks | `DocumentChunks` table |
| Embeddings | `VectorChunks_{dimensions}` tables (`vec_chunks_{dimensions}` with SQLite) |
| Questions, answers, citations | `Conversations`, `ConversationMessages`, `MessageCitations` tables |
| API keys (encrypted) | `AIProviderConfigurations` table |
| Cloud storage connections (account name, encrypted refresh token) | `CloudConnections` table. Access tokens are kept in memory only. |
| Encryption key ring | `keys/` |
| Logs | `logs/`. They hold ids, sizes and timings, never document text, questions, answers or keys. |
| Password reset messages (only without a mail server) | `outbox/`. Each holds an email address and a reset link; removed after a day. |

**What the AI provider receives.** While indexing: the full text of each document, in chunks, to create embeddings
(nothing, in keyword-only mode).
While chatting: your question, recent conversation turns, and the retrieved passages.

**Can the provider retain it?** That is governed by your agreement with the provider, not by DocuMind, and DocuMind
cannot verify it. The app makes this visible and controllable in these ways:

- The Settings page states, above the provider list, what is sent and that retention is the provider's decision.
- You choose the provider, endpoint and models per user. Pointing DocuMind at Azure OpenAI in your own tenant, or at
  a local model server, keeps content off third-party services entirely.
- Hosts are allow-listed (`Ai:AllowedHosts`), so content cannot go to an endpoint the operator has not approved.
- No telemetry or analytics are sent by the app.

**What a cloud storage service learns.** That DocuMind is connected to the account, which folders you open and which
files you import. Your questions and answers are never sent to it. DocuMind can read the whole drive, because the services offer no
narrower permission that still allows browsing, but it only lists the folders you open and only copies the files you
select. An imported file is an ordinary document from then on: its text goes to your AI provider like that of an upload.

**Disconnecting** deletes the stored token. Google Drive and Dropbox are also told to revoke it. Microsoft has no way to
revoke a single token, so remove DocuMind in your Microsoft account as well if you want the permission itself gone.
Documents you already imported stay until you delete them.

**Deleting everything for a document.** Press **Delete** on the document. This removes the source file and all its
versions, its chunks, its vectors and its processing jobs, and blanks the excerpts that earlier answers had quoted
from it. The answers themselves stay in your chat history until you delete those conversations (**Delete chat**, beside
each chat in the menu). Deleting a knowledge base does the same for all its documents. Deletion is resumable: if the app stops
half-way, it finishes at the next start. Data already sent to the provider is outside DocuMind's reach.

Files and extracted text are **not** encrypted by the app. Use disk encryption (BitLocker, LUKS, FileVault) if the
machine may be lost or shared.

## Security choices

| Area | Choice |
|---|---|
| Sign-in | ASP.NET Core Identity, cookie authentication. Cookie is `HttpOnly`, `Secure`, `SameSite=Lax`, 14-day sliding expiry. Lockout for 10 minutes after 5 failures. Open circuits re-check the security stamp, so a password change ends other sessions. |
| Password reset | The link carries a signed token that works once and for 60 minutes, and the account's id, not its email address. The page shows the same text whether or not the account exists, and messages are sent in the background so the wait for a mail server does not give it away either. One message per account every 2 minutes. With SMTP, links start with the configured `Email:PublicUrl`, never the request's Host header. The token is kept out of the logs. A reset ends other sessions and clears a lockout. |
| Isolation | Every query filters by owner id, including the keyword search and the vector search (where the owner is the first key of the index). Another user's ids return "not found", never "forbidden". |
| API keys | Encrypted with ASP.NET Core Data Protection, with the owner's id in the purpose string, so ciphertext moved to another user's row cannot be decrypted. Only the last four characters are ever sent to the browser. Never logged. |
| Cloud storage | OAuth authorization code flow with PKCE and read-only permissions. The `state` value works once, for 10 minutes, and only for the user and service it was made for. Refresh tokens are encrypted like API keys but with a separate purpose; tokens never reach the browser. Requests go only to `CloudStorage:AllowedHosts` over HTTPS, with the same address checks as AI endpoints; every redirect is checked again and never carries the token. |
| Links | Users choose the address, so the server must not become a way into its own network. Only HTTPS on port 443 and only public addresses, checked when connecting and again for every redirect (at most 5). No cookies or credentials are sent. Addresses are not logged, and only a fingerprint is stored, because they can contain keys. |
| Key ring | In `keys/`, outside the database. Protected with DPAPI on Windows. **On Linux and in Docker it is stored unencrypted unless you configure `KeyProtection:CertificatePath`**; the app logs a warning at start-up when it is unprotected. |
| SSRF | Provider endpoints must be HTTPS and on the host allow-list. The resolved IP is checked again when the socket connects (defeating DNS rebinding); loopback, private, link-local and cloud metadata addresses are refused; redirects are off. `Ai:TrustedPrivateHosts` is the only exception and is empty by default. |
| CSRF | Antiforgery tokens on every form and on the upload and sign-out endpoints. |
| Browser | Strict Content-Security-Policy (no inline script or style), `X-Content-Type-Options`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, HSTS outside localhost. |
| Uploads | Extension and content checks, size limit enforced while streaming, server-generated file names. Downloads are sent as attachments in a sandboxed CSP; only PDFs open inline. |
| Abuse | Rate limits per client for all requests, sign-in, uploads, and questions per user. |
| Prompt injection | See [Grounding rules](#grounding-rules). |
| Audit | Sign-ins, password resets, provider changes, uploads, cloud connections, imports and deletions are written to `logs/audit-*.log` with a correlation id. |
| Errors | One exception handler. API calls get RFC 9457 problem details; pages get an error page with a correlation id. No stack traces outside Development. |

No secrets are in source or committed configuration. `.env` and `App_Data` are ignored by git.

**If you expose the app beyond your own machine:** put it behind a TLS reverse proxy, set
`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, set `Auth:AllowRegistration=false` after creating your account, and
configure the key-ring certificate.

## Scale: the vector search ceiling

Vector search is **exact**: every question is compared with every vector the owner has, so search time grows linearly
with the number of chunks, O(n). There is no approximate index.

- Measured on the development machine: about **80 ms for 20,000 vectors**, both on SQL Server (3,072 dimensions) and on
  sqlite-vec (1,536 dimensions).
- Practical ceiling: **tens of thousands of chunks per user**. At roughly 500 tokens a chunk, 50,000 chunks is
  about 25 million tokens of text, or several tens of thousands of pages.
- The app logs a warning when the store passes `VectorStore:WarnAtChunkCount` (default 50,000), and logs the
  current count at every start.
- The keyword search is also linear, so it does not change the ceiling.
- With SQLite, only one writer can work at a time. That suits one person; it does not suit many people uploading at once.

SQL Server's `vector` type holds at most 1,998 numbers. Longer embeddings, such as the 3,072 of `gemini-embedding-001` and
`text-embedding-3-large`, are split over several columns and the partial results are added up. The scores are exact.

## Docker

```powershell
docker compose up --build
```

Then open <http://localhost:8080>. The container listens only on `127.0.0.1`, runs as a non-root user, and keeps
all state in the `documind-data` volume mounted at `/data`. The image uses **SQLite**, so that one container is enough. To
use a SQL Server instead, set `DOCUMIND_DB_PROVIDER=SqlServer` and `DOCUMIND_DB_CONNECTION` in `.env`; the container
cannot use Windows authentication, so the connection string needs a SQL login. Copy `.env.example` to `.env` to change the port and
other options.

To process documents in a separate container (same image, different entry point):

```powershell
docker compose -f docker-compose.yml -f docker-compose.worker.yml up --build
```

Both containers share the volume. This works because the queue lives in the database and jobs are claimed with
leases. With SQLite it must be a local volume, as SQLite does not work reliably on network file systems.

Notes:

- The image is Debian-based (glibc). sqlite-vec does not publish musl binaries, so Alpine images will not work.
- Health: `GET /health/live` and `GET /health/ready` (database and vector store). The compose health check runs
  `dotnet DocuMind.Web.dll --health-check`, because the image has no `curl`.
- Mount a PFX and set `DOCUMIND_KEY_CERT_PATH` / `DOCUMIND_KEY_CERT_PASSWORD` to encrypt the key ring.
- Back up by stopping the containers and copying the volume. `keys/` must be kept with the database, or stored
  API keys can no longer be decrypted and have to be entered again.

Without Docker, the worker runs the same way:

```powershell
$env:Processing__RunInWebProcess = "false"; dotnet run --project src/DocuMind.Web
```

```powershell
dotnet run --project src/DocuMind.Worker
```

## Tests

```powershell
dotnet test --solution DocuMind.slnx
```

426 tests; no network access or API key is needed. They use SQLite, and the SQL Server tests are skipped unless you name a
server. They create databases named `DocuMindTest_*` there and drop them at the end:

```powershell
$env:DOCUMIND_TEST_SQLSERVER = "Server=localhost;Integrated Security=true;TrustServerCertificate=true"
```

Set `$env:DOCUMIND_TEST_PROVIDER = "SqlServer"` as well to run the whole integration suite on SQL Server.

| Project | What it covers |
|---|---|
| `tests/DocuMind.UnitTests` (166) | Chunking, citation parsing, grounding, keyword ranking (BM25), cost estimates, format handlers (including corrupt and mislabelled files), Markdown sanitising, endpoint policy, mail and cloud storage settings, and architecture rules. |
| `tests/DocuMind.IntegrationTests` (260) | Real services on a temporary database: sign-in, password reset (by file and over SMTP to a stand-in mail server), CSRF, security headers, upload, indexing, retries, restart recovery, deletion, retrieval, keyword-only mode, chat, citations, cross-user access, prompt injection, invalid keys, timeouts, empty retrieval, large documents, duplicates, the import from SQLite, and cloud storage: connecting, token renewal, browsing and importing for all three services, and import from links, including addresses that must be refused. |

The AI provider is replaced in two ways: an in-memory `IAiClientFactory` for most tests, and the FakeOpenAI server
for tests of the real OpenAI adapter over HTTP. The cloud storage services are replaced by the FakeCloud server, which the
real adapters call over HTTP.

`VectorStoreContractTests` is an abstract suite that defines what every vector store must do. It runs against both
`SqlServerVectorStore` and `SqliteVecVectorStore`; a new store needs only a subclass that overrides `CreateStoreAsync`.

`ArchitectureTests` fail the build if a layer references a database provider it should not, or if vector SQL is used
outside the vector stores.

## Architecture notes

```
src/
  DocuMind.Domain          Entities and enums. No dependencies.
  DocuMind.Application     Use cases and ports (IVectorStore, IAppDbContext, IFileStorage, IAiClientFactory, ...).
  DocuMind.Infrastructure  Adapters: EF Core, SQL Server and SQLite with their vector stores, file storage, OpenAI, format handlers, workers.
  DocuMind.Web             Blazor UI, sign-in, upload/download endpoints, composition root.
  DocuMind.Worker          Optional separate host for document processing.
tests/
  DocuMind.UnitTests, DocuMind.IntegrationTests, DocuMind.FakeOpenAI, DocuMind.FakeCloud
```

- **Every persistence touchpoint is behind an abstraction.** Application code sees `IAppDbContext` (provider-neutral
  EF Core), `IVectorStore`, `IKeywordSearch` and `IFileStorage`. The database provider and vector store are chosen
  in exactly one method, `AddPersistence` in
  [DependencyInjection.cs](src/DocuMind.Infrastructure/DependencyInjection.cs).
- **`IVectorStore`** offers upsert, delete by document, search (top-K with a mandatory owner, knowledge-base and
  model filter), count and health check. Both stores keep one table per embedding dimension inside the application
  database, so a document and its vectors are saved or removed together.
- **SQL Server** databases are created with read-committed snapshot isolation, and **SQLite** runs in WAL mode, so reading
  never waits for a document that is being indexed. Contexts are short-lived; writes are batched in short transactions.
- **Background work** uses a database queue with leases, heartbeats and fencing rather than Hangfire or Quartz:
  one job type did not justify another dependency and schema.
- **Blazor** runs in interactive server mode, so chat streaming needs no separate API. Sign-in pages are static
  server-rendered forms, because cookies can only be set on a normal HTTP response.
- **Extending:** a new file format is one `IDocumentFormatHandler`; a new provider type is a case in
  `OpenAiClientFactory` or a second `IAiClientFactory`; a new cloud storage service is one `ICloudStorageProvider`.

### Third-party packages

Microsoft packages are used wherever one exists. The others, and why:

| Package | Why |
|---|---|
| `sqlite-vec` | Vector search in SQLite. Pre-release (`0.1.7-alpha`). SQL Server needs no extension. |
| `OpenAI` (official SDK) via `Microsoft.Extensions.AI.OpenAI` | The provider's own client behind Microsoft's abstraction. |
| `PdfPig` | PDF text with page numbers. Managed code, Apache-2.0, no native dependencies. |
| `DocumentFormat.OpenXml` | Microsoft's library for DOCX. |
| `Markdig` + `HtmlSanitizer` | Markdown to HTML, then an allow-list sanitiser. .NET has neither built in. |
| `Microsoft.ML.Tokenizers` | Microsoft's tokenizer, for token budgets. |
| `Serilog` | Required by the brief. |
| `MailKit` | Sends password reset messages over SMTP. Microsoft's documentation recommends it over the built-in `SmtpClient`. |
| `xunit.v3` | Tests. |

## Known limitations

- **sqlite-vec is pre-release** (SQLite only). The contract tests and the readiness health check exist to catch a regression when
  it is upgraded.
- **Prompt injection is reduced, not eliminated.** A model can still *quote* misleading text from a document, with
  a citation pointing at it. The defences ensure it cannot act, cannot invent a source, and cannot reach another
  user's data. Only upload documents you would be willing to read yourself.
- **Scanned PDFs** without a text layer produce no text and fail with a clear message. OCR is out of scope.
- **Not verified here:** the Docker image was not built on the development machine (no Docker daemon), and no call
  was made to the real OpenAI service (no key). The OpenAI adapter is tested over HTTP against the stand-in server.
  Likewise, OneDrive, Google Drive and Dropbox were tested only against a stand-in server written from their documentation,
  not with real accounts.
- **Cloud storage:** imports run while the knowledge base page is open; leaving it stops the files that have not started.
  Files that others have shared with you are not listed. There is no automatic synchronisation. Token renewal is coordinated within one
  web process, so several web servers would need shared coordination.
- **OneDrive downloads change on 1 April 2027:** Microsoft [starts removing](https://devblogs.microsoft.com/microsoft365dev/pre-authenticated-tempauth-urls-are-retiring-move-to-microsoft-entra-id-tokens-before-april-1-2027/)
  the temporary download addresses. DocuMind also accepts the file sent directly, which is the announced replacement, but
  that could only be tested against the stand-in server. Try an import after that date.
- **Cost figures are estimates** from a price table you maintain.
- Out of scope for this version, with interfaces left open: collections, team sharing,
  feedback buttons, OCR, retention rules, multilingual tuning, a central AI account.

---

## Appendix: Moving from SQLite to SQL Server

The import copies accounts, encrypted API keys, cloud storage connections, knowledge bases, documents, chats, usage records and vectors into an
**empty** SQL Server database. Vectors are copied, not recomputed, so there is no embedding cost. The SQLite file is
only read.

1. Stop the app, and the worker if you use it.
2. Set `Database:Provider` to `SqlServer` and `Database:ConnectionString` as in the [Quick start](#quick-start). The
   database is created if it does not exist.
3. Run the import with the same `Storage:RootPath` as before:

   ```powershell
   dotnet run --project src/DocuMind.Web -- --import-sqlite
   ```

   It prints the number of rows copied into each table. Everything happens in one transaction, so a failed import
   leaves the SQL Server database empty.
4. Start the app.

**Keep `App_Data`.** `files/` holds the uploaded documents and `keys/` decrypts the API keys and cloud storage tokens; both are still used. Once
you are satisfied, `documind.db` and its `-wal` and `-shm` files can be archived or deleted.

To go back, set `Database:Provider` to `Sqlite`. Changes made on SQL Server in the meantime are not copied back.

### Changing the schema

Each provider has its own migrations, so a change to the model needs two:

```powershell
dotnet ef migrations add <Name> --context AppDbContext --project src/DocuMind.Infrastructure --startup-project src/DocuMind.Web --output-dir Persistence/Migrations/Sqlite
```

```powershell
dotnet ef migrations add <Name> --context SqlServerAppDbContext --project src/DocuMind.Infrastructure --startup-project src/DocuMind.Web --output-dir Persistence/Migrations/SqlServer
```
