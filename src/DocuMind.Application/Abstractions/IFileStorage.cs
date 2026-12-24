namespace DocuMind.Application.Abstractions;

/// <summary>An upload that has been received but not yet accepted. Disposing it removes the temporary data unless committed.</summary>
public interface IStagedFile : IAsyncDisposable
{
    long SizeBytes { get; }
    string Sha256 { get; }
    Stream OpenRead();

    /// <returns>The storage key of the permanent copy.</returns>
    Task<string> CommitAsync(Guid ownerId, Guid documentId, int versionNumber, CancellationToken cancellationToken = default);
}

public interface IFileStorage
{
    /// <summary>Streams the source to temporary storage while hashing it. Fails once <paramref name="maxBytes"/> is exceeded.</summary>
    Task<IStagedFile> StageAsync(Stream source, long maxBytes, CancellationToken cancellationToken = default);
    Task<Stream> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default);
    Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default);

    /// <summary>Removes every version of a document. Succeeds if nothing is there.</summary>
    Task DeleteDocumentAsync(Guid ownerId, Guid documentId, CancellationToken cancellationToken = default);
}
