using DocuMind.Application.Documents;
using DocuMind.Application.KnowledgeBases;
using DocuMind.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;

namespace DocuMind.Web.Services;

/// <summary>
/// Optional sample data for local development: a demo account with a knowledge base built from the files in /samples.
/// Runs only when Seed:Enabled is true and Seed:DemoPassword is supplied from outside source control.
/// </summary>
internal sealed class DemoSeeder(IServiceScopeFactory scopes, IConfiguration configuration, IHostEnvironment environment, KnowledgeBaseService knowledgeBases,
    DocumentService documents, ILogger<DemoSeeder> logger) : IHostedLifecycleService
{
    public const string DemoEmail = "demo@documind.local";

    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        if (!configuration.GetValue<bool>("Seed:Enabled"))
        {
            return;
        }
        var password = configuration["Seed:DemoPassword"];
        if (string.IsNullOrEmpty(password))
        {
            logger.LogInformation("Sample data was not created because Seed:DemoPassword is not set. Register an account in the app, or see the README");
            return;
        }
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        if (await users.FindByEmailAsync(DemoEmail) != null)
        {
            return;
        }
        var user = new ApplicationUser { UserName = DemoEmail, Email = DemoEmail, DisplayName = "Demo user" };
        var created = await users.CreateAsync(user, password);
        if (!created.Succeeded)
        {
            logger.LogWarning("The demo account was not created: {Errors}", string.Join(" ", created.Errors.Select(e => e.Description)));
            return;
        }
        var knowledgeBaseId = await knowledgeBases.SaveAsync(user.Id, null, "Sample company documents", "Fictional documents for trying out DocuMind.", cancellationToken);
        var folder = Path.GetFullPath(configuration["Seed:SamplesPath"] ?? Path.Combine("..", "..", "samples"), environment.ContentRootPath);
        var count = 0;
        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder).Where(f => documents.SupportedExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())))
            {
                await using var content = File.OpenRead(file);
                await documents.UploadAsync(user.Id, knowledgeBaseId, Path.GetFileName(file), content, ct: cancellationToken);
                count++;
            }
        }
        logger.LogInformation("Created the demo account {Email} with {Count} sample documents", DemoEmail, count);
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
