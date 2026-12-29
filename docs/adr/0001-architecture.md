# ADR 0001 — DocuMind AI architecture

- **Status:** Accepted. Sections 4, 5 and 12 are superseded by [ADR 0002](0002-sql-server.md): SQL Server 2025 is now the default for data and vectors, and pgvector is no longer planned.
- **Date:** 2026-12-24
- **Scope:** first iteration (SQLite + sqlite-vec), with a designed path to SQL Server + pgvector

## 1. Context

DocuMind AI is a personal, multi-user-safe web app that answers questions from uploaded documents with
verifiable citations. It must run with zero infrastructure today and allow the storage backend to be replaced
later without touching the Domain, Application or Web layers.

## 2. Solution structure

| Project | Responsibility | May reference |
|---|---|---|
| `DocuMind.Domain` | Entities, enums, invariants. No packages. | – |
| `DocuMind.Application` | Use cases, RAG, chunking, ingestion, and the **ports** (`IVectorStore`, `IKeywordSearch`, `IAppDbContext`, `IFileStorage`, `ISecretProtector`, `IAiClientFactory`, `IDocumentFormatHandler`). | Domain, EF Core (provider-neutral), `Microsoft.Extensions.AI.Abstractions` |
| `DocuMind.Infrastructure` | Adapters: EF Core provider + migrations, Identity, sqlite-vec, file system, Data Protection, OpenAI, PDF/DOCX/TXT/MD handlers. | Application |
| `DocuMind.Web` | Blazor UI, HTTP endpoints, security headers, rate limits. Runs the processing worker in-process by default. | Infrastructure (composition root only) |
| `DocuMind.Worker` | Thin console host that runs the *same* processing worker as a separate process. | Infrastructure |
| `tests/*` | Unit and integration tests. | all |

Application depends on `Microsoft.EntityFrameworkCore` (not on any provider). Wrapping EF in hand-written
repositories would add a layer without improving portability, because EF Core already is the portability layer.
An architecture test fails the build if Application or Web touches SQLite or sqlite-vec types.

## 3. Runtime and packages

.NET 10 is the current LTS (.NET 11 is STS), so every Microsoft package is pinned to its 10.0.x line.

| Third-party package | Why it is needed |
|---|---|
| `sqlite-vec` | Required by the brief. **Only published as a pre-release** (`0.1.7-alpha.2.1`). Pinned exactly and isolated behind `IVectorStore`. |
| `PdfPig` | Microsoft ships no PDF text extractor. Pure managed, Apache-2.0. |
| `Markdig` | CommonMark parser, used for ingestion and for rendering answers. |
| `HtmlSanitizer` | Allow-list sanitizer applied *after* Markdig; defence in depth against XSS and image-based data exfiltration. |
| `Serilog.AspNetCore` | Required by the brief. |
| `MailKit` | SMTP for password reset messages. The built-in `System.Net.Mail.SmtpClient` is marked by Microsoft as not recommended for new development; its documentation points to MailKit. Isolated behind `IEmailTransport`. |

`DocumentFormat.OpenXml`, `Microsoft.ML.Tokenizers` and `Microsoft.Extensions.AI.OpenAI` are Microsoft-maintained.

## 4. Application database: SQLite now, SQL Server later

- One file, `App_Data/documind.db`, in WAL mode with a busy timeout.
- Contexts are short-lived and created through a factory (Blazor circuits outlive any sensible context).
- Portability rules, enforced by tests over the EF model:
  - UTC `DateTime`, never `DateTimeOffset` (SQLite cannot order it).
  - Concurrency uses an application-managed `Guid` token, not `rowversion`.
  - Money is an integer (`nano-USD`), so `SUM` behaves identically on both providers.
  - No table is reachable by two cascade paths, which SQL Server rejects.
  - No provider-specific column types and no raw SQL in application code.

## 5. Vector store: sqlite-vec now, pgvector later

`IVectorStore` is the only way to reach vectors. `SqliteVecVectorStore` creates one `vec0` virtual table per
embedding dimension (`vec_chunks_1536`, …), because `vec0` columns have a fixed size and users can choose models.

- `owner_id` is the **partition key**, so another user's vectors are not even scanned.
- `knowledge_base_id`, `document_id`, `index_run_id` and `embedding_model` are filterable metadata, applied *inside*
  the KNN search rather than after it. Vectors from different models are never compared.
- These tables are owned by the store, not by EF migrations; the store creates them on demand.
- **Transactions.** Write methods accept an optional `DbTransaction`. A store in the same database enlists in it, making
  chunk + vector writes atomic. A store elsewhere (pgvector) ignores it. Callers never *rely* on enlistment: see §7.
- **Ceiling.** Search is brute-force O(n). Measured on the dev machine: ~80 ms over 20,000 × 1536-d vectors. The practical
  ceiling is tens of thousands of chunks. The store logs a warning past `VectorStore:WarnAtChunkCount` (default 50,000).

### Keyword search

`IKeywordSearch` is implemented once, portably: EF `LIKE` picks candidates ordered by number of matching terms, then BM25
ranks them in memory. SQLite FTS5 would be faster but would add a second storage component to rewrite during the swap. It is
O(n), like the vector search, so it does not lower the ceiling. FTS5 / SQL Server full-text can be added behind the interface.

## 6. Background jobs

`DocumentProcessingJobs` in the application database **is** the queue; an in-memory signal only shortens the polling delay.

- **Claim:** a conditional `UPDATE` takes a time-limited lease. Only one worker can win, across threads or processes.
- **Restart recovery:** a crashed worker's lease expires and the job is claimed again.
- **Fencing:** every batch transaction first renews the lease. If the lease was lost, the job cancelled, or the document
  deleted, zero rows match and the batch rolls back. A stale worker cannot write.
- **Idempotency:** output is tagged with an *index run id* (the job id). A run begins by deleting its own earlier output, and
  becomes visible only when `Document.ActiveIndexRunId` is switched in the final transaction. Reprocessing or replacing a
  document therefore leaves the old index searchable until the new one is complete.
- **Retries:** transient faults (timeouts, 429, 5xx) back off exponentially. Permanent faults (corrupt file, bad key) fail at once.
- **Short writes:** chunks and vectors are written 100 at a time. Embedding calls happen outside transactions.

Hangfire/Quartz were rejected: extra dependency and schema for one job type.

## 7. Deletion

Files, chunks and vectors can never share one transaction on every backend, so deletion is a resumable sequence:

1. Mark the document `Deleting` and cancel its jobs (commit). It is now invisible to lists, search and chat.
2. Delete the source files.
3. In one transaction: delete vectors, chunks and the document; blank excerpts held by old citations.

A sweeper resumes any document left in `Deleting`. Each step is idempotent. On SQLite step 3 is fully atomic; with pgvector
the vector delete commits first and the same sweeper compensates for a crash. **No code changes in the delete path.**

## 8. Secrets

- API keys are encrypted with ASP.NET Core Data Protection. The purpose string includes the owner's id, so ciphertext copied
  to another user's row cannot be decrypted.
- The key ring lives in `App_Data/keys`, outside the database. On Windows it is wrapped with DPAPI. Elsewhere an X.509
  certificate can be configured; without one the app logs a warning at startup.
- Only the last four characters are ever returned to the UI. Keys are never logged.

Azure Key Vault was rejected for now: it would require provisioning a cloud service for a personal app.

## 9. AI provider abstraction

`IAiClientFactory` returns `Microsoft.Extensions.AI` clients (`IChatClient`, `IEmbeddingGenerator`). OpenAI, Azure OpenAI (its
OpenAI-compatible `/openai/v1/` endpoint) and generic OpenAI-compatible endpoints share one adapter. Chat and embedding
defaults are selected independently, so they can use different keys or providers.

**SSRF:** endpoints must be HTTPS and on the configured host allow-list. Resolved addresses are checked again *when the socket
connects*, which defeats DNS rebinding; redirects are disabled. Local model servers need an explicit operator opt-in
(`Ai:TrustedPrivateHosts`).

## 10. Grounding

- Retrieval fuses vector and keyword rankings with Reciprocal Rank Fusion.
- The embedding model is optional. Without one, documents are indexed without vectors and retrieval uses the keyword
  ranking alone, so a chat-only provider is enough to run the app. Documents record the model that indexed them (or none).
- If nothing relevant is retrieved, the fixed "couldn't find sufficient information" reply is returned **without calling the model**.
- Sources are sent in a separate message inside a per-request random boundary, and the system prompt declares them to be data.
- The model cites `[n]`. Only numbers that match a supplied source survive. Name, page and section come from the database, never
  from the model, so a citation cannot be invented.
- If general knowledge is off and an answer has no valid citation, it is replaced with the "not found" reply. This also
  neutralises injected instructions that try to replace the answer.
- The model has no tools and no authority; authorization is enforced in queries, so no prompt can affect it.

## 11. Where data lives

| Data | Location |
|---|---|
| Source files | `App_Data/files/{user}/{document}/{version}` (names are GUIDs) |
| Extracted text, chunks | `DocumentChunks` table in `App_Data/documind.db` |
| Embeddings | `vec_chunks_*` tables in the same file |
| Prompts and chat history | `Conversations`, `ConversationMessages`, `MessageCitations` in the same file |
| Encrypted API keys | `AIProviderConfigurations` in the same file |
| Encryption key ring | `App_Data/keys` |
| Logs | `App_Data/logs`; never contain document text, prompts or keys |

## 12. What the storage swap changes

| Changes | Stays the same |
|---|---|
| A SQL Server branch in `AddPersistence` | Domain, Application, Web, Worker |
| A new migrations assembly for SQL Server | Entity model and configurations |
| `PgVectorVectorStore : IVectorStore` | Ingestion, retrieval, chat, delete path |
| Connection strings, one-off data copy | `VectorStoreContractTests` (run against the new store) |

**Migrations:** *all* SQLite migrations must be regenerated for SQL Server, because migrations capture provider column types.
They live under `Persistence/Migrations/Sqlite`. Known differences: `TEXT` GUIDs become `uniqueidentifier`, `TEXT` dates become
`datetime2`, unbounded `TEXT` becomes `nvarchar(max)`, and `LIKE` case-sensitivity follows the SQL Server collation.

**Estimated effort for one developer:** provider and migrations 1 day; `PgVectorVectorStore` 1–2 days; data copy script 1 day;
testing and cut-over 1–2 days. About **4–6 days**. Vectors are copied, not recomputed, so there is no re-embedding cost.

## 13. Consequences

- One process and one folder to run, back up and move.
- SQLite allows one writer at a time. Fine for personal use; not for many simultaneous uploads.
- The app depends on a pre-release native extension. Contract tests and the readiness health check cover the risk.
- Source files and extracted text are not encrypted by the app. Use disk encryption (BitLocker/LUKS) if that matters.
