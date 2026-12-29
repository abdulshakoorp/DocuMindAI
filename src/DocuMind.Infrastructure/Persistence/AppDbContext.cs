using DocuMind.Application.Abstractions;
using DocuMind.Domain;
using DocuMind.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace DocuMind.Infrastructure.Persistence;

/// <summary>The model is provider-neutral: no column types, SQL fragments or provider annotations.</summary>
public class AppDbContext(DbContextOptions options, TimeProvider time)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options), IAppDbContext
{
    public DbSet<AIProviderConfiguration> AIProviderConfigurations => Set<AIProviderConfiguration>();
    public DbSet<KnowledgeBase> KnowledgeBases => Set<KnowledgeBase>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentVersion> DocumentVersions => Set<DocumentVersion>();
    public DbSet<DocumentChunk> DocumentChunks => Set<DocumentChunk>();
    public DbSet<DocumentProcessingJob> DocumentProcessingJobs => Set<DocumentProcessingJob>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationKnowledgeBase> ConversationKnowledgeBases => Set<ConversationKnowledgeBase>();
    public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();
    public DbSet<MessageCitation> MessageCitations => Set<MessageCitation>();
    public DbSet<AIUsageLog> AIUsageLogs => Set<AIUsageLog>();
    public DbSet<ApplicationSetting> ApplicationSettings => Set<ApplicationSetting>();
    public DbSet<CloudConnection> CloudConnections => Set<CloudConnection>();

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        Stamp();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        Stamp();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    private void Stamp()
    {
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var entry in ChangeTracker.Entries<Entity>())
        {
            if (entry.State == EntityState.Added)
            {
                entry.Entity.CreatedAtUtc = now;
                entry.Entity.UpdatedAtUtc = now;
            }
            else if (entry.State == EntityState.Modified)
            {
                entry.Entity.UpdatedAtUtc = now;
                entry.Entity.ConcurrencyStamp = Guid.NewGuid();
            }
        }
        foreach (var entry in ChangeTracker.Entries<ApplicationUser>().Where(e => e.State == EntityState.Added))
        {
            entry.Entity.CreatedAtUtc = now;
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        configuration.Properties<DateTime>().HaveConversion<UtcConverter>();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<ApplicationUser>().ToTable("ApplicationUsers");

        Owned<AIProviderConfiguration>(builder, e =>
        {
            e.Property(x => x.Endpoint).HasMaxLength(500);
            e.Property(x => x.EncryptedApiKey).HasMaxLength(4000);
            e.Property(x => x.LastTestMessage).HasMaxLength(1000);
            e.HasIndex(x => x.OwnerId);
        });
        Owned<KnowledgeBase>(builder, e =>
        {
            e.Property(x => x.Description).HasMaxLength(500);
            e.HasIndex(x => new { x.OwnerId, x.Name }).IsUnique();
        });
        Owned<Document>(builder, e =>
        {
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.Property(x => x.StatusMessage).HasMaxLength(1000);
            e.Property(x => x.SourceFileId).HasMaxLength(400);
            // Documents are deleted one by one, so that files and vectors go with them.
            e.HasOne(x => x.KnowledgeBase).WithMany(x => x.Documents).HasForeignKey(x => x.KnowledgeBaseId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.OwnerId, x.KnowledgeBaseId, x.ContentHash });
            e.HasIndex(x => x.Status);
        });
        Owned<DocumentVersion>(builder, e =>
        {
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.HasOne(x => x.Document).WithMany(x => x.Versions).HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.DocumentId, x.VersionNumber }).IsUnique();
        });
        Owned<DocumentChunk>(builder, e =>
        {
            e.Property(x => x.Content).HasMaxLength(int.MaxValue);
            e.Property(x => x.Heading).HasMaxLength(500);
            e.HasOne(x => x.Document).WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.DocumentId, x.IndexRunId, x.Order }).IsUnique();
            e.HasIndex(x => new { x.OwnerId, x.KnowledgeBaseId });
        });
        Owned<DocumentProcessingJob>(builder, e =>
        {
            e.Property(x => x.Error).HasMaxLength(1000);
            e.HasOne(x => x.Document).WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.Status, x.NextAttemptAtUtc });
            e.HasIndex(x => x.DocumentId);
        });
        Owned<Conversation>(builder, e => e.HasIndex(x => new { x.OwnerId, x.LastMessageAtUtc }));
        builder.Entity<ConversationKnowledgeBase>(e =>
        {
            e.HasKey(x => new { x.ConversationId, x.KnowledgeBaseId });
            e.HasOne(x => x.Conversation).WithMany(x => x.KnowledgeBases).HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.KnowledgeBase).WithMany().HasForeignKey(x => x.KnowledgeBaseId).OnDelete(DeleteBehavior.Cascade);
        });
        Owned<ConversationMessage>(builder, e =>
        {
            e.Property(x => x.Content).HasMaxLength(int.MaxValue);
            e.HasOne(x => x.Conversation).WithMany(x => x.Messages).HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ConversationId, x.Sequence }).IsUnique();
        });
        Owned<MessageCitation>(builder, e =>
        {
            e.Property(x => x.Heading).HasMaxLength(500);
            e.Property(x => x.Excerpt).HasMaxLength(2000);
            e.HasOne(x => x.Message).WithMany(x => x.Citations).HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.MessageId, x.Number }).IsUnique();
            // Not a foreign key: a citation outlives its document.
            e.HasIndex(x => x.DocumentId);
        });
        Owned<AIUsageLog>(builder, e => e.HasIndex(x => new { x.OwnerId, x.CreatedAtUtc }));
        Owned<ApplicationSetting>(builder, e =>
        {
            e.Property(x => x.Value).HasMaxLength(4000);
            e.HasIndex(x => new { x.OwnerId, x.Key }).IsUnique();
        });
        Owned<CloudConnection>(builder, e =>
        {
            e.Property(x => x.EncryptedRefreshToken).HasMaxLength(int.MaxValue);
            e.HasIndex(x => new { x.OwnerId, x.Provider }).IsUnique();
        });
    }

    private static void Owned<T>(ModelBuilder builder, Action<EntityTypeBuilder<T>> configure) where T : OwnedEntity
    {
        var entity = builder.Entity<T>();
        entity.HasKey(x => x.Id);
        entity.Property(x => x.Id).ValueGeneratedNever();
        entity.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
        // Restrict, because SQL Server rejects a table that can be reached by more than one cascade path.
        entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Restrict);
        configure(entity);

        // Every string gets a bounded length unless it was given one, so SQL Server can index and size the columns.
        foreach (var property in entity.Metadata.GetProperties().Where(p => p.ClrType == typeof(string) && p.GetMaxLength() is null))
        {
            property.SetMaxLength(200);
        }
    }
}

/// <summary>Providers return DateTime with an unspecified kind; everything stored here is UTC.</summary>
internal sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
    v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v,
    v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

internal sealed class AppDbContextFactory(IDbContextFactory<AppDbContext> factory) : IAppDbContextFactory
{
    public async Task<IAppDbContext> CreateAsync(CancellationToken cancellationToken = default) => await factory.CreateDbContextAsync(cancellationToken);
}
