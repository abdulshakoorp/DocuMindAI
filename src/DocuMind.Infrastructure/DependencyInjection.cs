using System.Security.Cryptography.X509Certificates;
using DocuMind.Application;
using DocuMind.Application.Abstractions;
using DocuMind.Infrastructure.Ai;
using DocuMind.Infrastructure.Cloud;
using DocuMind.Infrastructure.Email;
using DocuMind.Infrastructure.Formats;
using DocuMind.Infrastructure.Persistence;
using DocuMind.Infrastructure.Processing;
using DocuMind.Infrastructure.Security;
using DocuMind.Infrastructure.Storage;
using DocuMind.Infrastructure.Vectors;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Registers everything shared by the web app and the standalone worker.</summary>
    public static IServiceCollection AddDocuMind(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddApplication();
        services.AddOptions<StorageOptions>().BindConfiguration(StorageOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<DatabaseOptions>().BindConfiguration(DatabaseOptions.Section);
        services.AddOptions<VectorStoreOptions>().BindConfiguration(VectorStoreOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<AiOptions>().BindConfiguration(AiOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<DataPaths>();

        AddPersistence(services, configuration);
        AddKeyProtection(services, configuration);

        services.AddSingleton<LocalFileStorage>();
        services.AddSingleton<IFileStorage>(p => p.GetRequiredService<LocalFileStorage>());
        services.AddSingleton<ISecretProtector, SecretProtector>();
        services.AddSingleton<IAuditLog, AuditLog>();
        services.AddSingleton<EndpointPolicy>();
        services.AddSingleton<IAiClientFactory, OpenAiClientFactory>();
        services.AddOptions<LinkImportOptions>().BindConfiguration(LinkImportOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<ILinkDownloader, LinkDownloader>();

        // A new document format needs only a new handler here.
        services.AddSingleton<IDocumentFormatHandler, PdfHandler>();
        services.AddSingleton<IDocumentFormatHandler, DocxHandler>();
        services.AddSingleton<IDocumentFormatHandler, PlainTextHandler>();
        services.AddSingleton<IDocumentFormatHandler, MarkdownHandler>();

        services.AddHealthChecks()
            .AddDbContextCheck<AppDbContext>("database", tags: ["ready"])
            .AddCheck<VectorStoreHealthCheck>("vector-store", tags: ["ready"]);
        return services;
    }

    /// <summary>Runs the document queue in this process.</summary>
    public static IServiceCollection AddDocumentProcessing(this IServiceCollection services)
    {
        services.AddHostedService<DocumentProcessingWorker>();
        services.AddHostedService<MaintenanceWorker>();
        return services;
    }

    /// <summary>Lets users import documents from cloud storage. A new service needs only a new provider here.</summary>
    public static IServiceCollection AddCloudStorage(this IServiceCollection services)
    {
        services.AddOptions<CloudStorageOptions>().BindConfiguration(CloudStorageOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<IValidateOptions<CloudStorageOptions>, CloudStorageOptionsValidator>();
        services.AddSingleton<CloudHttp>();
        services.AddSingleton<ICloudStorageProvider, OneDriveProvider>();
        services.AddSingleton<ICloudStorageProvider, GoogleDriveProvider>();
        services.AddSingleton<ICloudStorageProvider, DropboxProvider>();
        return services;
    }

    /// <summary>Sends account messages, such as password reset links, in the background of this process.</summary>
    public static IServiceCollection AddEmail(this IServiceCollection services)
    {
        services.AddOptions<EmailOptions>().BindConfiguration(EmailOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<EmailOptions>, EmailOptionsValidator>();
        services.AddSingleton<IEmailTransport>(p => p.GetRequiredService<IOptions<EmailOptions>>().Value.UsesSmtp
            ? ActivatorUtilities.CreateInstance<SmtpEmailTransport>(p)
            : ActivatorUtilities.CreateInstance<FileEmailTransport>(p));
        services.AddSingleton<EmailDispatcher>();
        services.AddSingleton<IEmailOutbox>(p => p.GetRequiredService<EmailDispatcher>());
        services.AddHostedService(p => p.GetRequiredService<EmailDispatcher>());
        return services;
    }

    /// <summary>The only place that chooses a database and a vector store.</summary>
    private static void AddPersistence(IServiceCollection services, IConfiguration configuration)
    {
        var provider = configuration.GetSection(DatabaseOptions.Section).Get<DatabaseOptions>()?.Provider ?? new DatabaseOptions().Provider;
        switch (provider)
        {
            case "Sqlite":
                // An unset variable in a container arrives as an empty string.
                services.AddSingleton(p => new SqliteConnectionSettings(p.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString is { Length: > 0 } configured
                    ? configured : $"Data Source={p.GetRequiredService<DataPaths>().Database}"));
                services.AddSingleton<SqliteConnectionSetup>();
                services.AddDbContextFactory<AppDbContext>((p, options) => options
                    .UseSqlite(p.GetRequiredService<SqliteConnectionSettings>().ConnectionString)
                    .AddInterceptors(p.GetRequiredService<SqliteConnectionSetup>()));
                services.AddSingleton<IVectorStore, SqliteVecVectorStore>();
                break;
            case "SqlServer":
                services.AddSingleton(p => new SqlServerConnectionSettings(p.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString));
                // Connection-level retries are built into the driver. EF's own retry strategy is left off because it does not allow the explicit transactions used here.
                services.AddDbContextFactory<SqlServerAppDbContext>((p, options) => options
                    .UseSqlServer(p.GetRequiredService<SqlServerConnectionSettings>().ConnectionString)
                    .AddInterceptors(new SqlServerCancellation()));
                services.AddSingleton<IDbContextFactory<AppDbContext>, SqlServerContextFactory>();
                services.AddScoped<AppDbContext>(p => p.GetRequiredService<SqlServerAppDbContext>());
                services.AddSingleton<IVectorStore, SqlServerVectorStore>();
                break;
            default:
                throw new InvalidOperationException($"Database:Provider \"{provider}\" is not supported. Use \"SqlServer\" or \"Sqlite\".");
        }
        services.AddSingleton<IAppDbContextFactory, AppDbContextFactory>();
        services.AddHostedService<DatabaseInitializer>();
    }

    private static void AddKeyProtection(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDataProtection().SetApplicationName("DocuMind");
        services.AddOptions<KeyManagementOptions>().Configure<DataPaths, ILoggerFactory>((options, paths, loggers) =>
            options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(paths.Keys), loggers));

        var settings = configuration.GetSection(KeyProtectionOptions.Section).Get<KeyProtectionOptions>();
        if (!string.IsNullOrEmpty(settings?.CertificatePath))
        {
            services.AddDataProtection().ProtectKeysWithCertificate(X509CertificateLoader.LoadPkcs12FromFile(settings.CertificatePath, settings.CertificatePassword));
        }
        else if (OperatingSystem.IsWindows())
        {
            services.AddDataProtection().ProtectKeysWithDpapi();
        }
    }
}
