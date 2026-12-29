using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Application.Documents;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocuMind.Application.Cloud;

/// <param name="Blocked">Why this file cannot be imported, or null if it can.</param>
public sealed record CloudEntry(string Id, string Name, bool IsFolder, long? SizeBytes, string? Blocked);

public sealed record CloudListing(IReadOnlyList<CloudEntry> Entries, string? NextPage);

public enum CloudImportOutcome
{
    Added,
    Updated,

    /// <summary>The knowledge base already has this content.</summary>
    Unchanged,
}

public sealed record CloudImportResult(CloudImportOutcome Outcome, string Name);

/// <summary>Brings in files from cloud storage and from web addresses, through the same door as uploads.</summary>
public sealed class CloudImportService(
    CloudConnectionService connections,
    DocumentService documents,
    IAppDbContextFactory contexts,
    ILinkDownloader links,
    IOptions<UploadOptions> options) : IDisposable
{
    private const string LinkSource = "link";

    private readonly PartitionedRateLimiter<Guid> _limiter = PartitionedRateLimiter.Create<Guid, Guid>(user =>
        RateLimitPartition.GetSlidingWindowLimiter(user, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = options.Value.MaxCloudImportsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
        }));

    /// <param name="folderId">Null for the top folder.</param>
    public async Task<CloudListing> BrowseAsync(Guid ownerId, string provider, string? folderId = null, string? page = null, CancellationToken ct = default)
    {
        CheckId(folderId);
        var result = await connections.UseAsync(ownerId, provider, (p, token) => p.ListFolderAsync(token, folderId, page, ct), ct);
        var entries = result.Items
            .Select(i => new CloudEntry(i.Id, i.Name, i.IsFolder, i.SizeBytes, i.IsFolder ? i.Unavailable : WhyBlocked(i)))
            .OrderByDescending(e => e.IsFolder).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new CloudListing(entries, result.NextPage);
    }

    /// <summary>
    /// Downloads one file and stores it like an upload. A file that was imported into this knowledge base before gets a new version,
    /// or is left alone if it has not changed.
    /// </summary>
    /// <param name="progress">Receives the number of bytes downloaded so far.</param>
    public async Task<CloudImportResult> ImportAsync(Guid ownerId, string provider, Guid knowledgeBaseId, string itemId, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        CheckId(itemId);
        var existing = await PrepareAsync(ownerId, knowledgeBaseId, provider, itemId, ct);

        // Name, size and type come from the service again, not from the page the user selected them on.
        var item = await connections.UseAsync(ownerId, provider, (p, token) => p.GetItemAsync(token, itemId, ct), ct);
        if (item.IsFolder || WhyBlocked(item) is not null)
        {
            throw new ValidationException(item.IsFolder ? "Folders cannot be imported. Open the folder and select files." : $"\"{item.Name}\" cannot be imported. {WhyBlocked(item)}");
        }
        if (existing != null && item.Revision != null && existing.SourceRevision == item.Revision)
        {
            return new CloudImportResult(CloudImportOutcome.Unchanged, existing.Name);
        }

        await using var content = await connections.UseAsync(ownerId, provider, (p, token) => p.OpenReadAsync(token, item, progress, ct), ct);
        return await StoreAsync(ownerId, knowledgeBaseId, item.Name, content, existing, new DocumentSource(provider, item.Id, item.Revision), ct);
    }

    /// <summary>Whether this server allows <see cref="ImportLinkAsync"/>.</summary>
    public bool LinksEnabled => links.IsEnabled;

    /// <summary>Downloads the file at a public web address and stores it like an upload. The same address again gives a new version if the file has changed.</summary>
    public async Task<CloudImportResult> ImportLinkAsync(Guid ownerId, Guid knowledgeBaseId, string link, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        if (link.Length > 4000 || !Uri.TryCreate(link.Trim(), UriKind.Absolute, out var address) || address.Scheme is not ("https" or "http"))
        {
            throw new ValidationException("This is not a complete web address. It has to start with https://.");
        }
        // The address may contain a key, so only a fingerprint of it is kept. The part after "#" never reaches the website.
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped))));
        var existing = await PrepareAsync(ownerId, knowledgeBaseId, LinkSource, fingerprint, ct);

        await using var file = await links.OpenAsync(address, progress, ct);
        if (file.SizeBytes > options.Value.MaxFileSizeBytes)
        {
            throw new ValidationException($"The file is larger than the {options.Value.MaxFileSizeMb} MB limit.");
        }
        return await StoreAsync(ownerId, knowledgeBaseId, file.FileName, file.Content, existing, new DocumentSource(LinkSource, fingerprint, null), ct);
    }

    /// <summary>Everything that is checked before anything is downloaded. Access is checked again when the document is stored.</summary>
    /// <returns>The document that came from the same place before, if any.</returns>
    private async Task<Document?> PrepareAsync(Guid ownerId, Guid knowledgeBaseId, string provider, string fileId, CancellationToken ct)
    {
        using (var lease = _limiter.AttemptAcquire(ownerId))
        {
            if (!lease.IsAcquired)
            {
                throw new RateLimitedException("Too many imports. Wait a minute and try again.");
            }
        }
        await using var db = await contexts.CreateAsync(ct);
        if (!await db.KnowledgeBases.AnyAsync(k => k.Id == knowledgeBaseId && k.OwnerId == ownerId, ct))
        {
            throw new NotFoundException("The knowledge base");
        }
        return await db.Documents.AsNoTracking()
            .Where(d => d.OwnerId == ownerId && d.KnowledgeBaseId == knowledgeBaseId && d.Status != DocumentStatus.Deleting
                && d.SourceProvider == provider && d.SourceFileId == fileId)
            .OrderBy(d => d.CreatedAtUtc).FirstOrDefaultAsync(ct);
    }

    private async Task<CloudImportResult> StoreAsync(Guid ownerId, Guid knowledgeBaseId, string name, Stream content, Document? existing, DocumentSource source, CancellationToken ct)
    {
        try
        {
            var stored = await documents.UploadAsync(ownerId, knowledgeBaseId, name, content, existing?.Id, source, ct);
            return new CloudImportResult(existing is null ? CloudImportOutcome.Added : CloudImportOutcome.Updated, stored.Name);
        }
        catch (ConflictException)
        {
            return new CloudImportResult(CloudImportOutcome.Unchanged, name);
        }
    }

    private string? WhyBlocked(CloudItem item)
    {
        if (item.Unavailable != null)
        {
            return item.Unavailable;
        }
        if (!documents.SupportedExtensions.Contains(Path.GetExtension(item.Name).ToLowerInvariant()))
        {
            return "This file type is not supported.";
        }
        return item.SizeBytes switch
        {
            0 => "The file is empty.",
            { } size when size > options.Value.MaxFileSizeBytes => $"Larger than the {options.Value.MaxFileSizeMb} MB limit.",
            _ => null,
        };
    }

    /// <summary>An id becomes part of an address at the service, so it must not be able to point anywhere else.</summary>
    private static void CheckId(string? id)
    {
        if (id is not null && (id.Length is 0 or > 400 || id.Trim('.').Length == 0 || id.Any(c => char.IsControl(c) || c is '/' or '\\')))
        {
            throw new NotFoundException("The file");
        }
    }

    public void Dispose() => _limiter.Dispose();
}
