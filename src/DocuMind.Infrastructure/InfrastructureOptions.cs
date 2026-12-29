using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure;

public sealed class StorageOptions
{
    public const string Section = "Storage";

    /// <summary>Folder for the database, uploads, encryption keys and logs. Relative paths start at the content root.</summary>
    [Required]
    public string RootPath { get; set; } = "App_Data";
}

public sealed class DatabaseOptions
{
    public const string Section = "Database";

    /// <summary>"SqlServer" (2025 or later) or "Sqlite". Application data and vectors always live in the same database.</summary>
    public string Provider { get; set; } = "SqlServer";

    /// <summary>Required for SQL Server. For SQLite it defaults to documind.db in the storage root.</summary>
    public string? ConnectionString { get; set; }
}

public sealed class VectorStoreOptions
{
    public const string Section = "VectorStore";

    /// <summary>Search time grows with the number of vectors. A warning is logged above this count.</summary>
    [Range(1, int.MaxValue)]
    public int WarnAtChunkCount { get; set; } = 50_000;
}

public sealed class AiOptions
{
    public const string Section = "Ai";

    /// <summary>Hosts that may receive API keys and document text. "*.example.com" matches subdomains; add ":port" for ports other than 443.</summary>
    /// <remarks>Null means the built-in list. A configured list replaces it, so hosts can also be removed.</remarks>
    public List<string>? AllowedHosts { get; set; }

    public static IReadOnlyList<string> DefaultAllowedHosts { get; } = ["api.openai.com", "*.openai.azure.com", "*.cognitiveservices.azure.com", "*.services.ai.azure.com"];

    public IReadOnlyList<string> EffectiveAllowedHosts => AllowedHosts is { Count: > 0 } ? AllowedHosts : DefaultAllowedHosts;

    /// <summary>
    /// "host:port" entries that may be private or loopback addresses and may use plain HTTP, for local model servers.
    /// Empty by default, because it lets signed-in users reach those addresses through the server.
    /// </summary>
    public List<string> TrustedPrivateHosts { get; set; } = [];

    [Range(5, 600)]
    public int TimeoutSeconds { get; set; } = 100;

    [Range(0, 5)]
    public int MaxRetries { get; set; } = 2;
}

public sealed class KeyProtectionOptions
{
    public const string Section = "KeyProtection";

    /// <summary>Optional PFX that encrypts the key ring. Recommended on Linux, where DPAPI does not exist.</summary>
    public string? CertificatePath { get; set; }
    public string? CertificatePassword { get; set; }
}

/// <summary>Resolves every location the app writes to.</summary>
public sealed class DataPaths
{
    public DataPaths(IOptions<StorageOptions> options, IHostEnvironment environment)
        : this(Path.GetFullPath(options.Value.RootPath, environment.ContentRootPath))
    {
    }

    public DataPaths(string root)
    {
        Root = root;
        foreach (var folder in new[] { Root, Files, Staging, Keys, Logs })
        {
            Directory.CreateDirectory(folder);
        }
    }

    public string Root { get; }
    public string Database => Path.Combine(Root, "documind.db");
    public string Files => Path.Combine(Root, "files");
    public string Staging => Path.Combine(Root, "staging");
    public string Keys => Path.Combine(Root, "keys");
    public string Logs => Path.Combine(Root, "logs");

    /// <summary>Messages saved as files when no mail server is configured. Created on first use.</summary>
    public string Outbox => Path.Combine(Root, "outbox");
}
