using DocuMind.Application.Abstractions;
using DocuMind.Application.Common;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.Application.Chat;

public sealed record ConversationSummary(Guid Id, string Title, DateTime LastMessageAtUtc);

public sealed record CitationView(
    int Number, Guid? DocumentId, Guid? ChunkId, int VersionNumber, string DocumentName, int? PageStart, int? PageEnd, string? Section, string? Heading, string? Worksheet, string? Excerpt)
{
    /// <summary>For example "HR Documentation.pdf, Page 42" or "Payroll Configuration.docx, Section 5.3".</summary>
    public string Label
    {
        get
        {
            var location = PageStart is { } start
                ? PageEnd is { } end && end != start ? $"Pages {start}–{end}" : $"Page {start}"
                : Section != null ? $"Section {Section}"
                : Heading != null ? $"\"{Heading[(Heading.LastIndexOf(" > ", StringComparison.Ordinal) is var i and >= 0 ? i + 3 : 0)..]}\""
                : null;
            return string.Join(", ", new[] { DocumentName, Worksheet is null ? null : $"Sheet {Worksheet}", location }.Where(p => p != null));
        }
    }
}

public sealed record MessageView(Guid Id, MessageRole Role, MessageStatus Status, string Content, bool IsGrounded, DateTime CreatedAtUtc, IReadOnlyList<CitationView> Citations);

public sealed record ConversationView(Guid Id, string Title, bool AllowGeneralKnowledge, IReadOnlyList<Guid> KnowledgeBaseIds, IReadOnlyList<MessageView> Messages);

public sealed class ConversationService(IAppDbContextFactory contexts, IAuditLog audit)
{
    public async Task<IReadOnlyList<ConversationSummary>> ListAsync(Guid ownerId, string? search = null, int limit = 100, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var query = db.Conversations.AsNoTracking().Where(c => c.OwnerId == ownerId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[")}%";
            query = query.Where(c => EF.Functions.Like(c.Title, pattern, "\\") || c.Messages.Any(m => EF.Functions.Like(m.Content, pattern, "\\")));
        }
        return await query.OrderByDescending(c => c.LastMessageAtUtc).Take(limit)
            .Select(c => new ConversationSummary(c.Id, c.Title, c.LastMessageAtUtc)).ToListAsync(ct);
    }

    public async Task<ConversationView> GetAsync(Guid ownerId, Guid id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var conversation = await db.Conversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId, ct)
            ?? throw new NotFoundException("The conversation");
        var knowledgeBases = await db.ConversationKnowledgeBases.Where(k => k.ConversationId == id).Select(k => k.KnowledgeBaseId).ToListAsync(ct);
        var messages = await db.ConversationMessages.AsNoTracking().Include(m => m.Citations)
            .Where(m => m.ConversationId == id && m.OwnerId == ownerId).OrderBy(m => m.Sequence).ToListAsync(ct);
        return new ConversationView(conversation.Id, conversation.Title, conversation.AllowGeneralKnowledge, knowledgeBases, messages.Select(ToView).ToList());
    }

    public async Task RenameAsync(Guid ownerId, Guid id, string title, CancellationToken ct = default)
    {
        title = title.Trim();
        if (title.Length is 0 or > 120)
        {
            throw new ValidationException("Enter a title of up to 120 characters.");
        }
        await using var db = await contexts.CreateAsync(ct);
        if (await db.Conversations.Where(c => c.Id == id && c.OwnerId == ownerId).ExecuteUpdateAsync(s => s.SetProperty(c => c.Title, title), ct) == 0)
        {
            throw new NotFoundException("The conversation");
        }
    }

    public async Task DeleteAsync(Guid ownerId, Guid id, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        if (await db.Conversations.Where(c => c.Id == id && c.OwnerId == ownerId).ExecuteDeleteAsync(ct) == 0)
        {
            throw new NotFoundException("The conversation");
        }
        audit.Record("conversation.deleted", ownerId, id.ToString());
    }

    internal static MessageView ToView(ConversationMessage m) => new(
        m.Id, m.Role, m.Status, m.Content, m.IsGrounded, m.CreatedAtUtc,
        m.Citations.OrderBy(c => c.Number).Select(c => new CitationView(c.Number, c.DocumentId, c.ChunkId, c.VersionNumber, c.DocumentName,
            c.PageStart, c.PageEnd, c.Section, c.Heading, c.Worksheet, c.Excerpt)).ToList());
}
