# DocuMind AI

A personal document knowledge assistant. Upload PDF, Word, text and Markdown files, then ask questions in a
ChatGPT-style interface. Answers are streamed, grounded in your documents, and every claim links to the passage it
came from. If your documents do not cover a question, DocuMind says so instead of guessing.

- **Stack:** .NET 10 (LTS), ASP.NET Core, Blazor Web App, EF Core, SQLite + [sqlite-vec](https://github.com/asg017/sqlite-vec), ASP.NET Core Identity, Serilog.
- **Runs as:** one process and one data folder. No other service is needed except an AI provider.
- **Designed for later:** SQL Server + pgvector. The swap is described in the [appendix](#appendix-migration-to-sql-server--pgvector); it is not built.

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
9. [Docker](#docker)
10. [Tests](#tests)
11. [Architecture notes](#architecture-notes)
12. [Known limitations](#known-limitations)
13. [Appendix: Migration to SQL Server + pgvector](#appendix-migration-to-sql-server--pgvector)

## Quick start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Supported platforms are those sqlite-vec
ships native binaries for: Windows x64, Linux x64/arm64 (glibc), macOS.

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

The database is created and migrated on first start, in `src/DocuMind.Web/App_Data` (ignored by git).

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
| A folder or volume for data | Yes | Created automatically. Back it up; it is the whole application state. |
| A TLS reverse proxy | Only if reachable from other machines | The app speaks HTTP and expects HTTPS to be terminated in front of it. |
| A PFX certificate | Recommended on Linux/Docker | Encrypts the key ring at rest. See [Security choices](#security-choices). |

No database server, queue, cache or search service is needed.

## Configuration

Settings come from `appsettings.json`, then environment variables (`Section__Key`), then user secrets in
Development. **AI keys are not configuration**: they are entered in the app and stored encrypted.

| Setting | Default | Meaning |
|---|---|---|
| `Storage:RootPath` | `App_Data` | Folder for the database, uploads, key ring and logs. |
| `Database:Provider` | `Sqlite` | Only `Sqlite` is implemented. |
| `Database:ConnectionString` | *(file in the storage root)* | Override the SQLite connection string. |
| `Auth:AllowRegistration` | `true` | Set to `false` once your account exists, if others can reach the app. |
| `Email:Delivery` | `File` | How password reset messages are delivered. `File` saves them in the `outbox` folder; `Smtp` sends them. See [Forgotten passwords](#forgotten-passwords). |
| `Email:PublicUrl` | *(the address of the request)* | The address people open the app at. Reset links start with it. Required for `Smtp`. |
| `Email:From` | *(none)* | Sender address. Required for `Smtp`. |
| `Email:Smtp:Host` / `Port` / `Security` | *(none)* / `587` / `StartTls` | Mail server. `Security` is `StartTls`, `SslOnConnect` or `None`. |
| `Email:Smtp:Username` / `Password` | *(none)* | Mail server sign-in. Keep the password in user secrets or an environment variable. |
| `Uploads:MaxFileSizeMb` | `100` | Largest accepted file. |
| `Uploads:MaxFilesPerSelection` | `20` | Files per drop. |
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
| `Rag:RequireCitations` | `true` | Replace uncited answers with the "not found" reply. |
| `Rag:MaxQuestionsPerMinute` | `20` | Per user. |
| `VectorStore:WarnAtChunkCount` | `50000` | Log a warning above this many vectors. |
| `Ai:AllowedHosts` | OpenAI, Azure OpenAI and DeepSeek hosts | Hosts that may receive keys and document text. A configured list replaces the default. |
| `Ai:TrustedPrivateHosts` | *(empty)* | `host:port` entries allowed to be private addresses and plain HTTP. |
| `Ai:TimeoutSeconds` / `Ai:MaxRetries` | `100` / `2` | Per provider call. |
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

Everything is on the machine that runs DocuMind, under `Storage:RootPath` (`App_Data`, or the `/data` volume in
Docker). Nothing is sent anywhere except to the AI provider you configure and, if you set up SMTP, password reset
messages to your mail server.

| Data | Location |
|---|---|
| Source files | `files/{user}/{document}/{version}`. Stored names are GUIDs; the original name is in the database. |
| Extracted text and chunks | `DocumentChunks` table in `documind.db` |
| Embeddings | `vec_chunks_{dimensions}` tables in the same file |
| Questions, answers, citations | `Conversations`, `ConversationMessages`, `MessageCitations` in the same file |
| API keys (encrypted) | `AIProviderConfigurations` in the same file |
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
| Isolation | Every query filters by owner id, including the keyword search and the vector search (where the owner is the partition key). Another user's ids return "not found", never "forbidden". |
| API keys | Encrypted with ASP.NET Core Data Protection, with the owner's id in the purpose string, so ciphertext moved to another user's row cannot be decrypted. Only the last four characters are ever sent to the browser. Never logged. |
| Key ring | In `keys/`, outside the database. Protected with DPAPI on Windows. **On Linux and in Docker it is stored unencrypted unless you configure `KeyProtection:CertificatePath`**; the app logs a warning at start-up when it is unprotected. |
| SSRF | Provider endpoints must be HTTPS and on the host allow-list. The resolved IP is checked again when the socket connects (defeating DNS rebinding); loopback, private, link-local and cloud metadata addresses are refused; redirects are off. `Ai:TrustedPrivateHosts` is the only exception and is empty by default. |
| CSRF | Antiforgery tokens on every form and on the upload and sign-out endpoints. |
| Browser | Strict Content-Security-Policy (no inline script or style), `X-Content-Type-Options`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, HSTS outside localhost. |
| Uploads | Extension and content checks, size limit enforced while streaming, server-generated file names. Downloads are sent as attachments in a sandboxed CSP; only PDFs open inline. |
| Abuse | Rate limits per client for all requests, sign-in, uploads, and questions per user. |
| Prompt injection | See [Grounding rules](#grounding-rules). |
| Audit | Sign-ins, password resets, provider changes, uploads and deletions are written to `logs/audit-*.log` with a correlation id. |
| Errors | One exception handler. API calls get RFC 9457 problem details; pages get an error page with a correlation id. No stack traces outside Development. |

No secrets are in source or committed configuration. `.env` and `App_Data` are ignored by git.

**If you expose the app beyond your own machine:** put it behind a TLS reverse proxy, set
`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`, set `Auth:AllowRegistration=false` after creating your account, and
configure the key-ring certificate.

## Scale: the vector search ceiling

sqlite-vec searches by **brute force**: every query compares against every vector the owner has, so search time
grows linearly with the number of chunks, O(n). There is no approximate index.

- Measured on the development machine: about **80 ms for 20,000 vectors of 1,536 dimensions**.
- Practical ceiling: **tens of thousands of chunks per user**. At roughly 500 tokens a chunk, 50,000 chunks is
  about 25 million tokens of text, or several tens of thousands of pages.
- The app logs a warning when the store passes `VectorStore:WarnAtChunkCount` (default 50,000), and logs the
  current count at every start.
- The keyword search is also linear, so it does not change the ceiling.
- SQLite allows one writer at a time. That suits one person; it does not suit many people uploading at once.

When you approach these limits, move to SQL Server + pgvector as described in the appendix.

## Docker

```powershell
docker compose up --build
```

Then open <http://localhost:8080>. The container listens only on `127.0.0.1`, runs as a non-root user, and keeps
all state in the `documind-data` volume mounted at `/data`. Copy `.env.example` to `.env` to change the port and
other options.

To process documents in a separate container (same image, different entry point):

```powershell
docker compose -f docker-compose.yml -f docker-compose.worker.yml up --build
```

Both containers share the volume. This works because the queue lives in the database and jobs are claimed with
leases; it must be a local volume, as SQLite does not work reliably on network file systems.

Notes:

- The image is Debian-based (glibc). sqlite-vec does not publish musl binaries, so Alpine images will not work.
- Health: `GET /health/live` and `GET /health/ready` (database and vector store). The compose health check runs
  `dotnet DocuMind.Web.dll --health-check`, because the image has no `curl`.
- Mount a PFX and set `DOCUMIND_KEY_CERT_PATH` / `DOCUMIND_KEY_CERT_PASSWORD` to encrypt the key ring.
- Back up by stopping the containers and copying the volume. `keys/` must be kept with `documind.db`, or stored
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

276 tests; no network access or API key is needed.

| Project | What it covers |
|---|---|
| `tests/DocuMind.UnitTests` (144) | Chunking, citation parsing, grounding, keyword ranking (BM25), cost estimates, format handlers (including corrupt and mislabelled files), Markdown sanitising, endpoint policy, mail settings, and architecture rules. |
| `tests/DocuMind.IntegrationTests` (132) | Real services on a temporary SQLite database: sign-in, password reset (by file and over SMTP to a stand-in mail server), CSRF, security headers, upload, indexing, retries, restart recovery, deletion, retrieval, keyword-only mode, chat, citations, cross-user access, prompt injection, invalid keys, timeouts, empty retrieval, large documents, duplicates. |

The AI provider is replaced in two ways: an in-memory `IAiClientFactory` for most tests, and the FakeOpenAI server
for tests of the real OpenAI adapter over HTTP.

`VectorStoreContractTests` is an abstract suite that defines what every vector store must do. `SqliteVecVectorStoreTests`
runs it today; a `PgVectorVectorStoreTests` subclass needs only to override `CreateStoreAsync`.

`ArchitectureTests` fail the build if a layer references a database provider it should not, or if sqlite-vec is
touched outside `SqliteVecVectorStore`.

## Architecture notes

```
src/
  DocuMind.Domain          Entities and enums. No dependencies.
  DocuMind.Application     Use cases and ports (IVectorStore, IAppDbContext, IFileStorage, IAiClientFactory, ...).
  DocuMind.Infrastructure  Adapters: EF Core + SQLite, sqlite-vec, file storage, OpenAI, format handlers, workers.
  DocuMind.Web             Blazor UI, sign-in, upload/download endpoints, composition root.
  DocuMind.Worker          Optional separate host for document processing.
tests/
  DocuMind.UnitTests, DocuMind.IntegrationTests, DocuMind.FakeOpenAI
```

- **Every persistence touchpoint is behind an abstraction.** Application code sees `IAppDbContext` (provider-neutral
  EF Core), `IVectorStore`, `IKeywordSearch` and `IFileStorage`. The database provider and vector store are chosen
  in exactly one method, `AddPersistence` in
  [DependencyInjection.cs](src/DocuMind.Infrastructure/DependencyInjection.cs).
- **`IVectorStore`** offers upsert, delete by document, search (top-K with a mandatory owner, knowledge-base and
  model filter), count and health check. `SqliteVecVectorStore` keeps one `vec0` table per embedding dimension,
  partitioned by owner, and loads the extension on every connection.
- **SQLite** runs in WAL mode with a busy timeout. Contexts are short-lived; writes are batched in short transactions.
- **Background work** uses a database queue with leases, heartbeats and fencing rather than Hangfire or Quartz:
  one job type did not justify another dependency and schema.
- **Blazor** runs in interactive server mode, so chat streaming needs no separate API. Sign-in pages are static
  server-rendered forms, because cookies can only be set on a normal HTTP response.
- **Extending:** a new file format is one `IDocumentFormatHandler`; a new provider type is a case in
  `OpenAiClientFactory` or a second `IAiClientFactory`.

### Third-party packages

Microsoft packages are used wherever one exists. The others, and why:

| Package | Why |
|---|---|
| `sqlite-vec` | Required by the brief. Pre-release (`0.1.7-alpha`). |
| `OpenAI` (official SDK) via `Microsoft.Extensions.AI.OpenAI` | The provider's own client behind Microsoft's abstraction. |
| `PdfPig` | PDF text with page numbers. Managed code, Apache-2.0, no native dependencies. |
| `DocumentFormat.OpenXml` | Microsoft's library for DOCX. |
| `Markdig` + `HtmlSanitizer` | Markdown to HTML, then an allow-list sanitiser. .NET has neither built in. |
| `Microsoft.ML.Tokenizers` | Microsoft's tokenizer, for token budgets. |
| `Serilog` | Required by the brief. |
| `MailKit` | Sends password reset messages over SMTP. Microsoft's documentation recommends it over the built-in `SmtpClient`. |
| `xunit.v3` | Tests. |

## Known limitations

- **sqlite-vec is pre-release.** The contract tests and the readiness health check exist to catch a regression when
  it is upgraded.
- **Prompt injection is reduced, not eliminated.** A model can still *quote* misleading text from a document, with
  a citation pointing at it. The defences ensure it cannot act, cannot invent a source, and cannot reach another
  user's data. Only upload documents you would be willing to read yourself.
- **Scanned PDFs** without a text layer produce no text and fail with a clear message. OCR is out of scope.
- **Not verified here:** the Docker image was not built on the development machine (no Docker daemon), and no call
  was made to the real OpenAI service (no key). The OpenAI adapter is tested over HTTP against the stand-in server.
- **Cost figures are estimates** from a price table you maintain.
- Out of scope for this version, with interfaces left open: SQL Server + pgvector, collections, team sharing,
  feedback buttons, OCR, retention rules, multilingual tuning, a central AI account.

---

## Appendix: Migration to SQL Server + pgvector

Target: application data in **SQL Server**, vectors in **PostgreSQL with pgvector**. Source files and the key ring
stay on disk. Domain, Application, Web and Worker do not change. Estimated effort for one developer: 4–6 days.

| Changes | Stays the same |
|---|---|
| One new `case` in `AddPersistence` | Entities, EF configurations, all services |
| A migrations assembly for SQL Server | Ingestion, retrieval, chat, deletion code |
| `PgVectorVectorStore : IVectorStore` | `VectorStoreContractTests` (run against the new store) |
| Configuration, and a one-off data copy | Files on disk, key ring |

### 1. Provision

- SQL Server 2019 or later (or Azure SQL). Create an empty database and turn on `READ_COMMITTED_SNAPSHOT`.
- PostgreSQL 15 or later with pgvector 0.8 or later. In the target database: `CREATE EXTENSION IF NOT EXISTS vector;`

### 2. Add packages

In `Directory.Packages.props`, add `Microsoft.EntityFrameworkCore.SqlServer` (same version as the other EF Core
packages), `Npgsql` and `Pgvector`. Reference all three from `DocuMind.Infrastructure.csproj`.

### 3. Add configuration

Add `ConnectionString` to `VectorStoreOptions` in
[InfrastructureOptions.cs](src/DocuMind.Infrastructure/InfrastructureOptions.cs). Supply both connection strings
as environment variables or secrets, never in committed files:

```
Database__Provider=SqlServer
Database__ConnectionString=Server=...;Database=DocuMind;...
VectorStore__ConnectionString=Host=...;Database=documind_vectors;...
```

### 4. Create the SQL Server migrations

Migrations record provider column types, so the SQLite ones in `Persistence/Migrations/Sqlite` cannot be reused.
They are regenerated from the same model.

```powershell
dotnet new classlib -o src/DocuMind.Migrations.SqlServer
```

```powershell
dotnet sln DocuMind.slnx add src/DocuMind.Migrations.SqlServer
```

```powershell
dotnet add src/DocuMind.Migrations.SqlServer reference src/DocuMind.Infrastructure
```

Add `Microsoft.EntityFrameworkCore.Design` to that project, and a design-time factory in it:

```csharp
internal sealed class SqlServerDesignTimeFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer("Server=.;Database=design-time", x => x.MigrationsAssembly("DocuMind.Migrations.SqlServer"))
            .Options, TimeProvider.System);
}
```

Then generate:

```powershell
dotnet ef migrations add InitialCreate --project src/DocuMind.Migrations.SqlServer --startup-project src/DocuMind.Migrations.SqlServer
```

Review the result. Expected differences from SQLite: GUIDs become `uniqueidentifier`, dates `datetime2`,
unbounded text `nvarchar(max)`. The model was written to avoid the usual blockers, and unit tests enforce this:
no `DateTimeOffset`, no `rowversion`, money as integers, and no table reachable by two cascade paths.

### 5. Implement `PgVectorVectorStore`

Create `src/DocuMind.Infrastructure/Vectors/PgVectorVectorStore.cs` implementing the five methods of
[IVectorStore](src/DocuMind.Application/Abstractions/IVectorStore.cs). Like the SQLite store, it creates its own
tables on demand, one per embedding dimension:

```sql
CREATE TABLE IF NOT EXISTS chunk_vectors_1536 (
    chunk_id          uuid PRIMARY KEY,
    owner_id          uuid NOT NULL,
    knowledge_base_id uuid NOT NULL,
    document_id       uuid NOT NULL,
    index_run_id      uuid NOT NULL,
    embedding_model   text NOT NULL,
    embedding         vector(1536) NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_chunk_vectors_1536_owner ON chunk_vectors_1536 (owner_id, knowledge_base_id);
CREATE INDEX IF NOT EXISTS ix_chunk_vectors_1536_document ON chunk_vectors_1536 (owner_id, document_id);
CREATE INDEX IF NOT EXISTS ix_chunk_vectors_1536_hnsw ON chunk_vectors_1536 USING hnsw (embedding vector_cosine_ops);
```

| Method | Implementation |
|---|---|
| `UpsertAsync` | `INSERT ... ON CONFLICT (chunk_id) DO UPDATE`, batched. |
| `DeleteByDocumentAsync` | `DELETE ... WHERE owner_id = @o AND document_id = @d`, plus `index_run_id = @r` or `<> @r` for `IndexRunScope`. Return the row count. |
| `SearchAsync` | `SELECT chunk_id, 1 - (embedding <=> @q) AS score, ... WHERE owner_id = @o AND knowledge_base_id = ANY(@kbs) AND embedding_model = @m ORDER BY embedding <=> @q LIMIT @k` |
| `CountByDocumentAsync` | `SELECT count(*) ...` |
| `CheckHealthAsync` | `SELECT extversion FROM pg_extension WHERE extname = 'vector'`, plus a total count. |

Points that the contract tests will hold you to:

- **Score is cosine similarity**, higher is closer. pgvector's `<=>` is cosine *distance*, hence `1 - distance`.
- **The owner, knowledge-base and model filters are mandatory** and applied in the query, never afterwards.
- **Ignore the `DbTransaction` argument.** It belongs to SQL Server. Callers do not rely on it: writes are
  idempotent per index run and deletion is resumable, so a crash between the two databases is repaired by the
  existing maintenance sweep.
- **Filtered HNSW searches can return fewer than K rows.** Run `SET LOCAL hnsw.iterative_scan = strict_order` in
  the search transaction.
- **HNSW indexes on `vector` support up to 2,000 dimensions.** For `text-embedding-3-large` (3,072) store or index
  as `halfvec`, or request 1,536 dimensions from the model.

### 6. Register the provider

Add the case to `AddPersistence` in [DependencyInjection.cs](src/DocuMind.Infrastructure/DependencyInjection.cs):

```csharp
case "SqlServer":
    services.AddDbContextFactory<AppDbContext>((p, options) => options.UseSqlServer(
        p.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString,
        sql => sql.MigrationsAssembly("DocuMind.Migrations.SqlServer").EnableRetryOnFailure()));
    services.AddSingleton<IVectorStore, PgVectorVectorStore>();
    break;
```

Reference `DocuMind.Migrations.SqlServer` from `DocuMind.Web` and `DocuMind.Worker` so the assembly is deployed.
Nothing else is registered differently: `DatabaseInitializer` already applies migrations and checks the vector
store at start-up through the abstractions.

### 7. Test

- Add `PgVectorVectorStoreTests : VectorStoreContractTests` overriding `CreateStoreAsync`, pointed at a test
  PostgreSQL (for example with Testcontainers). All 13 contract tests must pass unchanged.
- Run the integration suite against SQL Server. `TestApp.CreateAsync` accepts configuration overrides, so the
  provider and both connection strings can be passed there.
- Update `ArchitectureTests` so `Npgsql` is allowed only in `Infrastructure/Vectors` and
  `Microsoft.EntityFrameworkCore.SqlServer` only in the composition code.
- Check keyword search: `LIKE` follows the SQL Server collation. Use a case-insensitive collation to match
  today's behaviour.

### 8. Copy the data

Write this as a small console project that references Infrastructure; it is run once.

1. Stop the web app and the worker. Back up the whole data folder.
2. Start the new configuration once against the empty SQL Server database so the migrations run, then stop it.
3. **Application tables.** Open the SQLite database and the SQL Server database with the same `AppDbContext` model.
   Read each table with `AsNoTracking()` and insert in batches, in this order so foreign keys are satisfied:
   `ApplicationUsers`, `AspNetRoles`, the other `AspNet*` tables, `AIProviderConfigurations`, `KnowledgeBases`,
   `Documents`, `DocumentVersions`, `DocumentChunks`, `DocumentProcessingJobs`, `Conversations`,
   `ConversationKnowledgeBases`, `ConversationMessages`, `MessageCitations`, `AIUsageLogs`, `ApplicationSettings`.
   Ids are GUIDs generated by the application, so they are copied as they are.
4. **Vectors.** For each `vec_chunks_{n}` table in the SQLite file, read `chunk_id, owner_id, knowledge_base_id,
   document_id, index_run_id, embedding_model, embedding` (the embedding is a little-endian `float32` blob) and
   pass the rows to `PgVectorVectorStore.UpsertAsync`. Vectors are copied, not recomputed, so there is no
   embedding cost. The fallback, if you prefer not to write this step, is to press **Reprocess** on each document,
   which costs the embeddings again.
5. **Files and key ring.** Leave `files/` and `keys/` where they are and keep `Storage:RootPath` pointing at them.
   The key ring must be kept: without it, stored API keys cannot be decrypted and must be entered again.
6. **Verify.** Row counts per table must match. The count in each `chunk_vectors_{n}` table must equal the count
   in the matching `vec_chunks_{n}` table and the number of `DocumentChunks` whose run is the document's active run.

### 9. Cut over

1. Set `Database__Provider=SqlServer` and the two connection strings.
2. Start the app and check `GET /health/ready`.
3. Sign in, ask a question whose answer you know, open a citation, upload a small document, then delete it and
   confirm its rows are gone from both databases.
4. **Rollback** is a configuration change: remove the three settings and restart. The SQLite file is untouched by
   the copy. Anything created after the cut-over exists only in the new databases.

### What you gain, and what changes operationally

- Approximate (HNSW) vector search, so query time no longer grows linearly with the number of chunks.
- Many concurrent writers, and web and worker hosts on different machines (move `files/` to shared storage or
  implement `IFileStorage` for blob storage at the same time).
- Chunks and vectors no longer share a transaction. The index-run and resumable-delete design already assumes
  this, so no application code changes, but a crash can leave orphaned vectors until the maintenance sweep runs.
- Two databases to back up, in addition to the files and key ring.
