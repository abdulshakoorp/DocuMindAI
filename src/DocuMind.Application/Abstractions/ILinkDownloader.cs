namespace DocuMind.Application.Abstractions;

/// <summary>A file being downloaded from a web address.</summary>
/// <param name="SizeBytes">Null when the website does not say.</param>
public sealed record LinkedFile(Stream Content, string FileName, long? SizeBytes) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => Content.DisposeAsync();
}

/// <summary>Downloads files from addresses that users enter. The address is untrusted: it may point at the server's own network.</summary>
public interface ILinkDownloader
{
    bool IsEnabled { get; }

    /// <param name="progress">Receives the number of bytes downloaded so far.</param>
    Task<LinkedFile> OpenAsync(Uri address, IProgress<long>? progress = null, CancellationToken cancellationToken = default);
}
