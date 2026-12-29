using System.Text.RegularExpressions;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Ai;
using DocuMind.Application.Common;
using DocuMind.Application.Retrieval;
using DocuMind.Domain;
using DocuMind.Infrastructure.Identity;
using DocuMind.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Options;

namespace DocuMind.UnitTests;

/// <summary>Keeps the storage swap cheap: these rules fail the build when a shortcut is taken.</summary>
public partial class ArchitectureTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "DocuMind.slnx")))
        {
            folder = folder.Parent;
        }
        return folder?.FullName ?? throw new InvalidOperationException("The solution folder was not found.");
    }

    private static IEnumerable<(string Path, string Text)> Sources(string project) =>
        Directory.EnumerateFiles(Path.Combine(Root, "src", project), "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(f => (Path.GetRelativePath(Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    [Theory]
    [InlineData(typeof(Entity))]
    [InlineData(typeof(IVectorStore))]
    [InlineData(typeof(Program))]
    public void Domain_application_and_web_do_not_reference_a_database_provider(Type marker)
    {
        var references = marker.Assembly.GetReferencedAssemblies().Select(a => a.Name!);

        Assert.DoesNotContain(references, name => name.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) || name.Contains("SqlServer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Npgsql", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Vector_sql_is_used_only_inside_the_vector_stores()
    {
        var offenders = new[] { "DocuMind.Domain", "DocuMind.Application", "DocuMind.Infrastructure", "DocuMind.Web", "DocuMind.Worker" }
            .SelectMany(Sources)
            .Where(s => VectorSql().IsMatch(s.Text))
            .Select(s => s.Path)
            .Where(p => !p.StartsWith("src/DocuMind.Infrastructure/Vectors/", StringComparison.Ordinal) && p != "src/DocuMind.Infrastructure/Persistence/SqliteConnectionSetup.cs");

        Assert.Empty(offenders);
    }

    [Fact]
    public void Application_and_web_code_contain_no_raw_sql()
    {
        var offenders = new[] { "DocuMind.Domain", "DocuMind.Application", "DocuMind.Web", "DocuMind.Worker" }
            .SelectMany(Sources).Where(s => RawSql().IsMatch(s.Text)).Select(s => s.Path);

        Assert.Empty(offenders);
    }

    [Fact]
    public void The_model_uses_only_types_that_every_provider_supports()
    {
        using var context = new DesignTimeFactory().CreateDbContext([]);
        var properties = context.Model.GetEntityTypes().Where(e => e.ClrType.Assembly == typeof(Entity).Assembly).SelectMany(e => e.GetProperties()).ToList();

        Assert.NotEmpty(properties);
        Assert.All(properties, p =>
        {
            var type = Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType;
            Assert.True(type.IsEnum || new[] { typeof(Guid), typeof(string), typeof(int), typeof(long), typeof(bool), typeof(double), typeof(DateTime) }.Contains(type),
                $"{p.DeclaringType.Name}.{p.Name} is a {type.Name}");
            Assert.Null(p.FindAnnotation("Relational:ColumnType"));
            Assert.Null(p.FindAnnotation("Relational:DefaultValueSql"));
            Assert.Null(p.FindAnnotation("Relational:ComputedColumnSql"));
            Assert.True(p.ClrType != typeof(string) || p.GetMaxLength() != null, $"{p.DeclaringType.Name}.{p.Name} has no maximum length");
        });
    }

    [Fact]
    public void Every_owned_record_has_an_owner_and_a_concurrency_token()
    {
        using var context = new DesignTimeFactory().CreateDbContext([]);
        var owned = context.Model.GetEntityTypes().Where(e => typeof(OwnedEntity).IsAssignableFrom(e.ClrType)).ToList();

        Assert.Equal(12, owned.Count);
        Assert.All(owned, entity =>
        {
            var owner = Assert.Single(entity.GetForeignKeys(), fk => fk.PrincipalEntityType.ClrType == typeof(ApplicationUser));
            Assert.Equal(nameof(OwnedEntity.OwnerId), owner.Properties.Single().Name);
            Assert.True(entity.FindProperty(nameof(Entity.ConcurrencyStamp))!.IsConcurrencyToken);
            Assert.Contains(entity.GetIndexes(), i => i.Properties.Any(p => p.Name is nameof(OwnedEntity.OwnerId) or "DocumentId" or "MessageId" or "ConversationId"));
        });
    }

    /// <summary>SQL Server refuses to create a table that can be reached from one parent by two cascade paths.</summary>
    [Fact]
    public void No_table_has_more_than_one_cascade_path_from_the_same_parent()
    {
        using var context = new DesignTimeFactory().CreateDbContext([]);
        var entities = context.Model.GetEntityTypes().ToList();

        int Paths(IEntityType from, IEntityType to, int depth = 0) => depth > 10 ? 0 : from.GetReferencingForeignKeys()
            .Where(fk => fk.DeleteBehavior == DeleteBehavior.Cascade && fk.DeclaringEntityType != from)
            .Sum(fk => (fk.DeclaringEntityType == to ? 1 : 0) + Paths(fk.DeclaringEntityType, to, depth + 1));

        var conflicts = from parent in entities from child in entities where Paths(parent, child) > 1 select $"{parent.ClrType.Name} -> {child.ClrType.Name}";
        Assert.Empty(conflicts);
    }

    [GeneratedRegex(@"\bvec0\b|vec_chunks|VectorChunks_|VECTOR_DISTANCE|SqlVector|\bSqlCommand\b|vec_distance|vec_version|LoadExtension|sqlite_master|\bSqliteCommand\b|\bSqliteTransaction\b|PRAGMA ")]
    private static partial Regex VectorSql();

    [GeneratedRegex(@"FromSql|ExecuteSql|SqlQuery|\bDbCommand\b|CreateCommand\(")]
    private static partial Regex RawSql();
}

public class SmallServiceTests
{
    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    [Fact]
    public void Cost_uses_the_price_list_and_lets_the_user_override_it()
    {
        var pricing = new PricingOptions();
        pricing.Models["gpt-4o-mini"] = new ModelPrice { InputPerMillion = 0.15, OutputPerMillion = 0.6 };
        var estimator = new CostEstimator(new Monitor<PricingOptions>(pricing));

        // 1M input + 1M output tokens = $0.75 = 750,000,000 nano-USD.
        Assert.Equal(750_000_000, estimator.EstimateNanoUsd("GPT-4o-mini", 1_000_000, 1_000_000, null, null));
        Assert.Equal(3_000_000_000, estimator.EstimateNanoUsd("gpt-4o-mini", 1_000_000, 1_000_000, 1, 2));
        Assert.Equal(20_000, estimator.EstimateNanoUsd("my-embedding", 1000, 0, 0.02, null));
    }

    [Fact]
    public void Cost_is_unknown_rather_than_zero_for_a_model_without_a_price()
    {
        var estimator = new CostEstimator(new Monitor<PricingOptions>(new PricingOptions()));

        Assert.Null(estimator.EstimateNanoUsd("some-local-model", 1000, 1000, null, null));
    }

    [Fact]
    public void Search_terms_drop_filler_words_and_duplicates()
    {
        Assert.Equal(["overtime", "calculated", "25th", "5"], EfKeywordSearch.ExtractTerms("How is the overtime calculated? Overtime on the 25th... 5"));
        Assert.Empty(EfKeywordSearch.ExtractTerms("What is it?"));
        Assert.Equal(10, EfKeywordSearch.ExtractTerms(string.Join(" ", Enumerable.Range(1, 30).Select(i => $"term{i}"))).Count);
    }

    [Fact]
    public void Like_wildcards_cannot_be_injected_through_search_terms() =>
        Assert.Equal(["100", "off", "drop", "table"], EfKeywordSearch.ExtractTerms("100% off_ [drop] 'table'--"));

    [Fact]
    public void Bm25_prefers_the_chunk_that_matches_more_rare_terms()
    {
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var candidates = new List<(Guid, string, int)>
        {
            (a, "Overtime is paid at 1.5 times the hourly rate.", 12),
            (b, "Public holiday overtime is paid at 2.5 times the hourly rate. Holiday rules apply.", 18),
            (c, "The office is closed at night.", 8),
        };

        var ranked = EfKeywordSearch.RankBm25(["holiday", "overtime"], candidates).ToList();

        Assert.Equal(b, ranked[0].ChunkId);
        Assert.Equal(c, ranked[^1].ChunkId);
        Assert.Equal(0, ranked[^1].Score);
    }

    [Fact]
    public void Truncation_never_splits_a_character() =>
        Assert.Equal("ab…", Text.Truncate("ab😀cd", 4));
}
