# ADR 0002 — SQL Server 2025 for data and vectors

- **Status:** Accepted
- **Date:** 2026-12-29
- **Replaces:** sections 4, 5 and 12 of [ADR 0001](0001-architecture.md), which planned SQL Server for data and pgvector for vectors

## Decision

Application data and vectors live in one SQL Server 2025 database. SQLite with sqlite-vec remains as an option, for
Docker, for machines without SQL Server and for fast tests.

## Why not pgvector

SQL Server 2025 has a `vector` type and an exact `VECTOR_DISTANCE` function, which is all this app uses.

| | SQL Server for both | SQL Server + pgvector |
|---|---|---|
| Servers to run, secure and back up | 1 | 2 |
| Saving or deleting a document with its vectors | One transaction | Two, with clean-up after a crash |
| Longest vector in one column | 1,998 | 16,000 (2,000 with an index; 4,000 at half precision) |
| Mature approximate index | No | Yes (HNSW) |

The last row matters only well beyond the tens of thousands of chunks this app is meant for. `IVectorStore` still
allows another store to be added if that changes.

## How it works

- **Long vectors.** Popular models return 3,072 numbers, more than one column can hold. Vectors are scaled to length 1
  when stored, which turns cosine similarity into a dot product. The dot product of a split vector is the sum over its parts, so
  the vector is divided over as many columns as needed and the result stays exact. Rejected: shortening vectors (only some models
  allow it) and half-precision vectors (not available on the tested release).
- **One table per dimension,** `VectorChunks_{n}`, created on demand by the store. The clustered index starts with the owner, so
  another user's vectors are not read.
- **Two sets of migrations.** `SqlServerAppDbContext` derives from `AppDbContext` without changing the model, so that each
  provider has its own migrations. It also fixes the collation, so behaviour does not depend on the server's default.
- **Upload race.** SQLite allowed one writer at a time, which made the duplicate check safe. SQL Server does not, so an
  upload now locks its knowledge base row first.
- **No EF retry strategy,** because it does not allow the explicit transactions used here. Failed jobs are retried by the queue.

## Consequences

- SQL Server 2025 or Azure SQL is required unless SQLite is chosen. The app refuses to start on an older version and says why.
- The database and the `keys/` folder must be backed up together.
- Every schema change needs a migration for each provider.
