using System.Globalization;
using DocuMind.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Events;

namespace DocuMind.Infrastructure;

public static class Logging
{
    private const string Template = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {CorrelationId} {SourceContext} {Message:lj}{NewLine}{Exception}";

    /// <summary>Console and rolling files. Audit events also go to their own file, which is kept longer.</summary>
    public static IServiceCollection AddDocuMindLogging(this IServiceCollection services, string fileName) => services.AddSerilog((provider, logging) =>
    {
        var paths = provider.GetRequiredService<DataPaths>();
        logging
            .ReadFrom.Configuration(provider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>())
            .Enrich.FromLogContext()
            .WriteTo.Console(outputTemplate: Template, formatProvider: CultureInfo.InvariantCulture)
            .WriteTo.File(Path.Combine(paths.Logs, $"{fileName}-.log"), outputTemplate: Template, formatProvider: CultureInfo.InvariantCulture,
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14, shared: true)
            .WriteTo.Logger(audit => audit
                .Filter.ByIncludingOnly(e => e.Properties.TryGetValue(AuditLog.Marker, out var marker) && marker is ScalarValue { Value: true })
                .WriteTo.File(Path.Combine(paths.Logs, "audit-.log"), outputTemplate: Template, formatProvider: CultureInfo.InvariantCulture,
                    rollingInterval: RollingInterval.Day, retainedFileCountLimit: 365, shared: true));
    });
}
