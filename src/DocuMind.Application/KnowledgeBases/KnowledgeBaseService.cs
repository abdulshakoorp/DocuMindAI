using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Application.Documents;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.KnowledgeBases;

public sealed record KnowledgeBaseView(Guid Id, string Name, string? Description, int DocumentCount, int SearchableCount, DateTime CreatedAtUtc);

public sealed class KnowledgeBaseService(IAppDbContextFactory contexts, DocumentService documents, IAuditLog audit)
{
    public async Task<IReadOnlyList<KnowledgeBaseView>> ListAsync(Guid ownerId, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await Project(db.KnowledgeBases.AsNoTracking().Where(k => k.OwnerId == ownerId).OrderBy(k => k.Name)).ToListAsync(ct);
    }

    public async Task<KnowledgeBaseView> GetAsync(Guid ownerId, Guid id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        return await Project(db.KnowledgeBases.AsNoTracking().Where(k => k.OwnerId == ownerId && k.Id == id)).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("The knowledge base");
    }

    public async Task<Guid> SaveAsync(Guid ownerId, Guid? id, string name, string? description, CancellationToken ct = default)
    {
        name = name.Trim();
        description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (name.Length is 0 or > 100)
        {
            throw new ValidationException("Enter a name of up to 100 characters.");
        }
        if (description?.Length > 500)
        {
            throw new ValidationException("The description can have up to 500 characters.");
        }
        await using var db = await contexts.CreateAsync(ct);
        if (await db.KnowledgeBases.AnyAsync(k => k.OwnerId == ownerId && k.Name == name && k.Id != id, ct))
        {
            throw new ConflictException($"You already have a knowledge base named \"{name}\".");
        }
        KnowledgeBase item;
        if (id is null)
        {
            item = new KnowledgeBase { OwnerId = ownerId, Name = name };
            db.KnowledgeBases.Add(item);
        }
        else
        {
            item = await db.KnowledgeBases.FirstOrDefaultAsync(k => k.Id == id && k.OwnerId == ownerId, ct) ?? throw new NotFoundException("The knowledge base");
        }
        item.Name = name;
        item.Description = description;
        await db.SaveChangesAsync(ct);
        return item.Id;
    }

    /// <summary>Deletes the knowledge base and everything in it. Safe to repeat if it fails part-way.</summary>
    public async Task DeleteAsync(Guid ownerId, Guid id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (!await db.KnowledgeBases.AnyAsync(k => k.Id == id && k.OwnerId == ownerId, ct))
        {
            throw new NotFoundException("The knowledge base");
        }
        var ids = await db.Documents.Where(d => d.KnowledgeBaseId == id && d.OwnerId == ownerId && d.Status != DocumentStatus.Deleting).Select(d => d.Id).ToListAsync(ct);
        foreach (var documentId in ids)
        {
            await documents.DeleteAsync(ownerId, documentId, ct);
        }
        await documents.ResumeDeletionsAsync(ct);
        if (await db.Documents.AnyAsync(d => d.KnowledgeBaseId == id, ct))
        {
            throw new ConflictException("Some documents could not be deleted yet. Try again in a moment.");
        }
        await db.KnowledgeBases.Where(k => k.Id == id && k.OwnerId == ownerId).ExecuteDeleteAsync(ct);
        audit.Record("knowledge-base.deleted", ownerId, id.ToString());
    }

    private static IQueryable<KnowledgeBaseView> Project(IQueryable<KnowledgeBase> query) => query.Select(k => new KnowledgeBaseView(
        k.Id, k.Name, k.Description,
        k.Documents.Count(d => d.Status != DocumentStatus.Deleting),
        k.Documents.Count(d => d.Status != DocumentStatus.Deleting && d.ActiveIndexRunId != null),
        k.CreatedAtUtc));
}
