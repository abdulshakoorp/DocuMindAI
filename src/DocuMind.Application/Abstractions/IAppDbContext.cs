using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace DocuMind.Application.Abstractions;

/// <summary>Provider-neutral view of the application database. Must never expose provider-specific SQL.</summary>
public interface IAppDbContext : IAsyncDisposable
{
    DbSet<AIProviderConfiguration> AIProviderConfigurations { get; }
    DbSet<KnowledgeBase> KnowledgeBases { get; }
    DbSet<Document> Documents { get; }
    DbSet<DocumentVersion> DocumentVersions { get; }
    DbSet<DocumentChunk> DocumentChunks { get; }
    DbSet<DocumentProcessingJob> DocumentProcessingJobs { get; }
    DbSet<Conversation> Conversations { get; }
    DbSet<ConversationKnowledgeBase> ConversationKnowledgeBases { get; }
    DbSet<ConversationMessage> ConversationMessages { get; }
    DbSet<MessageCitation> MessageCitations { get; }
    DbSet<AIUsageLog> AIUsageLogs { get; }
    DbSet<ApplicationSetting> ApplicationSettings { get; }
    DbSet<CloudConnection> CloudConnections { get; }

    DatabaseFacade Database { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Creates short-lived contexts. Blazor circuits live far longer than a context should.</summary>
public interface IAppDbContextFactory
{
    Task<IAppDbContext> CreateAsync(CancellationToken cancellationToken = default);
}
