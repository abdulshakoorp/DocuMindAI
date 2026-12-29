using DocuMind.Application.Ai;
using DocuMind.Application.Chat;
using DocuMind.Application.Cloud;
using DocuMind.Application.Common;
using DocuMind.Application.Documents;
using DocuMind.Application.Ingestion;
using DocuMind.Application.KnowledgeBases;
using DocuMind.Application.Preferences;
using DocuMind.Application.Retrieval;
using DocuMind.Application.Usage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DocuMind.Application;

public static class DependencyInjection
{
    /// <summary>Every service is a stateless singleton. The user's id is an explicit argument, never ambient state.</summary>
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddOptions<UploadOptions>().BindConfiguration(UploadOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<ProcessingOptions>().BindConfiguration(ProcessingOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<RagOptions>().BindConfiguration(RagOptions.Section).ValidateDataAnnotations().ValidateOnStart();
        services.AddOptions<PricingOptions>().BindConfiguration(PricingOptions.Section);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<TokenCounter>();
        services.AddSingleton<CostEstimator>();
        services.AddSingleton<AiGateway>();
        services.AddSingleton<ProviderSettingsService>();
        services.AddSingleton<PreferencesService>();
        services.AddSingleton<JobSignal>();
        services.AddSingleton<JobQueue>();
        services.AddSingleton<Chunker>();
        services.AddSingleton<DocumentProcessor>();
        services.AddSingleton<DocumentService>();
        services.AddSingleton<CloudConnectionService>();
        services.AddSingleton<CloudImportService>();
        services.AddSingleton<KnowledgeBaseService>();
        services.AddSingleton<IKeywordSearch, EfKeywordSearch>();
        services.AddSingleton<RetrievalService>();
        services.AddSingleton<PromptBuilder>();
        services.AddSingleton<ChatRateLimiter>();
        services.AddSingleton<ChatService>();
        services.AddSingleton<ConversationService>();
        services.AddSingleton<UsageService>();
        return services;
    }
}
