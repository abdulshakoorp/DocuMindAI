using DocuMind.Application.Abstractions;
using DocuMind.Application.Ai;
using DocuMind.Application.Common;
using DocuMind.Domain;
using DocuMind.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.IntegrationTests;

public sealed class ProviderSettingsTests : IAsyncLifetime
{
    private const string Key = "sk-test-SECRETSECRETSECRET-9f3c";

    private TestApp _app = default!;

    public async ValueTask InitializeAsync() => _app = await TestApp.CreateAsync();

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static ProviderInput Input(string key = Key) => new() { Name = "OpenAI", ApiKey = key, ChatModel = "fake-chat", EmbeddingModel = "fake-embedding" };

    [Fact]
    public async Task The_api_key_is_encrypted_at_rest_and_masked_in_what_the_browser_gets()
    {
        var userId = await _app.CreateUserAsync(withAi: false);

        var view = await _app.Providers.SaveAsync(userId, Input());

        Assert.DoesNotContain("SECRET", view.MaskedApiKey);
        Assert.EndsWith("9f3c", view.MaskedApiKey);
        Assert.DoesNotContain(Key, System.Text.Json.JsonSerializer.Serialize(view));
        Assert.DoesNotContain(Key, System.Text.Json.JsonSerializer.Serialize(await _app.Providers.ListAsync(userId)));

        var stored = await _app.QueryAsync(db => db.AIProviderConfigurations.SingleAsync());
        Assert.DoesNotContain("SECRET", stored.EncryptedApiKey);
        Assert.Equal(Key, _app.Get<ISecretProtector>().Unprotect(userId, stored.EncryptedApiKey));

        // Nowhere in the database file, the logs or the audit trail.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in Directory.GetFiles(_app.Root, "*", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}keys{Path.DirectorySeparatorChar}")))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes);
            Assert.False(bytes.AsSpan().IndexOf("SECRETSECRETSECRET"u8) >= 0, $"The key was found in {file}");
        }
    }

    [Fact]
    public async Task A_stored_key_cannot_be_decrypted_for_another_user()
    {
        var alice = await _app.CreateUserAsync(withAi: false);
        var bob = await _app.CreateUserAsync("bob", withAi: false);
        await _app.Providers.SaveAsync(alice, Input());
        var stored = await _app.QueryAsync(db => db.AIProviderConfigurations.SingleAsync());

        Assert.ThrowsAny<Exception>(() => _app.Get<ISecretProtector>().Unprotect(bob, stored.EncryptedApiKey));
    }

    [Fact]
    public async Task Editing_keeps_the_stored_key_unless_the_destination_changes()
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        var saved = await _app.Providers.SaveAsync(userId, Input());

        var edited = Input(key: "");
        edited.Id = saved.Id;
        edited.ChatModel = "fake-chat";
        edited.Name = "Renamed";
        var view = await _app.Providers.SaveAsync(userId, edited);
        Assert.Equal(("Renamed", saved.MaskedApiKey), (view.Name, view.MaskedApiKey));

        // Otherwise a changed endpoint would receive the key that was meant for the old one.
        edited.Provider = AiProviderKind.OpenAICompatible;
        edited.Endpoint = "https://llm.example.com/v1";
        var error = await Assert.ThrowsAsync<ValidationException>(() => _app.Providers.SaveAsync(userId, edited));
        Assert.Contains("API key", error.Message);
    }

    [Fact]
    public async Task Saving_validates_the_input()
    {
        var userId = await _app.CreateUserAsync(withAi: false);

        await Assert.ThrowsAsync<ValidationException>(() => _app.Providers.SaveAsync(userId, Input(key: "")));
        await Assert.ThrowsAsync<ValidationException>(() => _app.Providers.SaveAsync(userId, new() { Name = "", ApiKey = Key, ChatModel = "fake-chat" }));
        await Assert.ThrowsAsync<ValidationException>(() => _app.Providers.SaveAsync(userId, new() { Name = "No models", ApiKey = Key }));
        await Assert.ThrowsAsync<ValidationException>(() => _app.Providers.SaveAsync(userId, new() { Name = "Hot", ApiKey = Key, ChatModel = "fake-chat", Temperature = 9 }));
        await Assert.ThrowsAsync<ValidationException>(() => _app.Providers.SaveAsync(userId, new() { Name = "Odd key", ApiKey = "sk-with spaces\nand a line break", ChatModel = "fake-chat" }));
        Assert.Empty(await _app.Providers.ListAsync(userId));
    }

    [Fact]
    public async Task Chat_and_embedding_models_can_come_from_different_configurations()
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        await _app.Providers.SaveAsync(userId, new() { Name = "Chat only", ApiKey = Key, ChatModel = "fake-chat" });
        Assert.Equal(new AiReadiness(true, false, null), await _app.Providers.GetReadinessAsync(userId));

        await _app.Providers.SaveAsync(userId, new() { Name = "Embeddings only", ApiKey = Key, EmbeddingModel = "fake-embedding" });

        Assert.Equal(new AiReadiness(true, true, "fake-embedding"), await _app.Providers.GetReadinessAsync(userId));
        var views = await _app.Providers.ListAsync(userId);
        Assert.Single(views, v => v.IsDefaultChat);
        Assert.Single(views, v => v.IsDefaultEmbedding);
        Assert.Equal("Chat only", (await _app.Get<AiGateway>().FindChatModelAsync(userId, CancellationToken.None))!.Configuration.Name);
        Assert.Equal("Embeddings only", (await _app.Get<AiGateway>().FindEmbeddingModelAsync(userId, CancellationToken.None))!.Configuration.Name);
    }

    [Fact]
    public async Task Testing_the_connection_reports_each_capability()
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        var saved = await _app.Providers.SaveAsync(userId, Input());
        Assert.Equal((CapabilityStatus.Untested, CapabilityStatus.Untested), (saved.ChatStatus, saved.EmbeddingStatus));

        var tested = await _app.Providers.TestAsync(userId, saved.Id);

        Assert.Equal((CapabilityStatus.Working, CapabilityStatus.Working), (tested.ChatStatus, tested.EmbeddingStatus));
        Assert.NotNull(tested.LastTestedAtUtc);
        Assert.Equal(["fake-chat", "fake-embedding"], await _app.Providers.ListModelsAsync(userId, saved.Id));
    }

    [Fact]
    public async Task Testing_with_an_invalid_key_reports_the_failure_without_echoing_the_key()
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        var saved = await _app.Providers.SaveAsync(userId, Input(FakeAiClientFactory.InvalidKey));

        var tested = await _app.Providers.TestAsync(userId, saved.Id);

        Assert.Equal((CapabilityStatus.Failed, CapabilityStatus.Failed), (tested.ChatStatus, tested.EmbeddingStatus));
        Assert.Contains("API key", tested.LastTestMessage);
        Assert.DoesNotContain(FakeAiClientFactory.InvalidKey, tested.LastTestMessage);
    }

    [Fact]
    public async Task Another_user_cannot_see_test_change_or_delete_a_configuration()
    {
        var alice = await _app.CreateUserAsync(withAi: false);
        var bob = await _app.CreateUserAsync("bob", withAi: false);
        var saved = await _app.Providers.SaveAsync(alice, Input());

        Assert.Empty(await _app.Providers.ListAsync(bob));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.Providers.TestAsync(bob, saved.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.Providers.ListModelsAsync(bob, saved.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.Providers.DeleteAsync(bob, saved.Id));
        var hijack = Input(key: "");
        hijack.Id = saved.Id;
        await Assert.ThrowsAsync<NotFoundException>(() => _app.Providers.SaveAsync(bob, hijack));
        Assert.Equal(new AiReadiness(false, false, null), await _app.Providers.GetReadinessAsync(bob));

        await _app.Providers.DeleteAsync(alice, saved.Id);
        Assert.Empty(await _app.Providers.ListAsync(alice));
    }
}
