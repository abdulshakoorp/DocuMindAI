using System.Buffers;
using System.Security.Cryptography;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;

namespace DocuMind.Infrastructure.Storage;

/// <summary>Stores uploads on disk. Paths are built only from GUIDs and numbers, never from user input.</summary>
internal sealed class LocalFileStorage(DataPaths paths) : IFileStorage
{
    public async Task<IStagedFile> StageAsync(Stream source, long maxBytes, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(paths.Staging, Guid.NewGuid().ToString("N"));
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size = 0;
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
            {
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    size += read;
                    if (size > maxBytes)
                    {
                        throw new ValidationException($"The file is larger than the {maxBytes / (1024 * 1024)} MB limit.");
                    }
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
            return new StagedFile(this, path, size, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        catch
        {
            File.Delete(path);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public Task<Stream> OpenReadAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        try
        {
            return Task.FromResult<Stream>(new FileStream(Resolve(storageKey), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536, FileOptions.Asynchronous));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new DocumentUnreadableException("The stored file is missing.", ex);
        }
    }

    public Task DeleteAsync(string storageKey, CancellationToken cancellationToken = default)
    {
        File.Delete(Resolve(storageKey));
        return Task.CompletedTask;
    }

    public Task DeleteDocumentAsync(Guid ownerId, Guid documentId, CancellationToken cancellationToken = default)
    {
        var folder = Path.Combine(paths.Files, ownerId.ToString("N"), documentId.ToString("N"));
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
        return Task.CompletedTask;
    }

    /// <summary>Removes uploads abandoned by a crash.</summary>
    public void DeleteStaleStagedFiles(TimeSpan olderThan)
    {
        foreach (var file in new DirectoryInfo(paths.Staging).EnumerateFiles().Where(f => f.LastWriteTimeUtc < DateTime.UtcNow - olderThan))
        {
            file.Delete();
        }
    }

    private string Resolve(string storageKey)
    {
        var full = Path.GetFullPath(Path.Combine(paths.Files, storageKey));
        // Keys come from our own database; this guards against a tampered row.
        if (!full.StartsWith(paths.Files + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The storage key points outside the storage folder.");
        }
        return full;
    }

    private sealed class StagedFile(LocalFileStorage storage, string path, long size, string sha256) : IStagedFile
    {
        public long SizeBytes => size;
        public string Sha256 => sha256;

        public Stream OpenRead() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);

        public Task<string> CommitAsync(Guid ownerId, Guid documentId, int versionNumber, CancellationToken cancellationToken = default)
        {
            var key = $"{ownerId:N}/{documentId:N}/v{versionNumber}";
            var target = storage.Resolve(key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // The database transaction decides which upload owns a version number; leftovers of a crashed attempt are replaced.
            File.Move(path, target, overwrite: true);
            return Task.FromResult(key);
        }

        public ValueTask DisposeAsync()
        {
            File.Delete(path);
            return ValueTask.CompletedTask;
        }
    }
}
