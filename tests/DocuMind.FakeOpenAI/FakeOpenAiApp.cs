using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DocuMind.FakeOpenAI;

/// <summary>The parts of the OpenAI HTTP API that DocuMind uses: models, embeddings and chat completions with streaming.</summary>
public static class FakeOpenAiApp
{
    /// <summary>Any other key is accepted. This one is rejected, to exercise the "invalid key" path.</summary>
    public const string InvalidKey = "sk-invalid";

    public static WebApplication Build(string[] args, string? url = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var app = builder.Build();
        if (url != null)
        {
            app.Urls.Add(url);
        }

        app.Use(async (context, next) =>
        {
            var key = context.Request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.Ordinal);
            if (key.Length == 0 || key == InvalidKey)
            {
                await WriteErrorAsync(context, 401, "invalid_api_key", "Incorrect API key provided.");
                return;
            }
            await next();
        });

        app.MapGet("/v1/models", () => Results.Json(new
        {
            @object = "list",
            data = new[] { FakeAi.ChatModel, FakeAi.EmbeddingModel }.Select(id => new { id, @object = "model", created = 0, owned_by = "documind" }),
        }));

        app.MapPost("/v1/embeddings", async (HttpContext context) =>
        {
            var body = (await JsonNode.ParseAsync(context.Request.Body))!;
            if (body["model"]?.GetValue<string>() != FakeAi.EmbeddingModel)
            {
                await WriteErrorAsync(context, 404, "model_not_found", "The model does not exist or you do not have access to it.");
                return;
            }
            var inputs = body["input"] is JsonArray array ? array.Select(i => i!.GetValue<string>()).ToList() : [body["input"]!.GetValue<string>()];
            var base64 = body["encoding_format"]?.GetValue<string>() == "base64";
            var tokens = inputs.Sum(i => i.Length / 4 + 1);
            await context.Response.WriteAsJsonAsync(new
            {
                @object = "list",
                model = FakeAi.EmbeddingModel,
                data = inputs.Select((input, index) =>
                {
                    var vector = FakeAi.Embed(input);
                    return new { @object = "embedding", index, embedding = base64 ? (object)Convert.ToBase64String(MemoryMarshal.AsBytes(vector.AsSpan())) : vector };
                }),
                usage = new { prompt_tokens = tokens, total_tokens = tokens },
            });
        });

        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            var body = (await JsonNode.ParseAsync(context.Request.Body))!;
            var model = body["model"]?.GetValue<string>();
            if (model != FakeAi.ChatModel)
            {
                await WriteErrorAsync(context, 404, "model_not_found", "The model does not exist or you do not have access to it.");
                return;
            }
            var messages = body["messages"]!.AsArray();
            string Content(JsonNode message) => message["content"] is JsonArray parts ? string.Concat(parts.Select(p => p!["text"]?.GetValue<string>())) : message["content"]?.GetValue<string>() ?? "";
            var system = Content(messages[0]!);
            var user = Content(messages[^1]!);
            var reply = FakeAi.Reply(system, user);
            var usage = new { prompt_tokens = messages.Sum(m => Content(m!).Length / 4 + 1), completion_tokens = reply.Length / 4 + 1, total_tokens = 0 };
            var id = $"chatcmpl-{Guid.NewGuid():N}";
            var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            if (body["stream"]?.GetValue<bool>() != true)
            {
                await context.Response.WriteAsJsonAsync(new
                {
                    id, @object = "chat.completion", created, model, usage,
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = reply }, finish_reason = "stop" } },
                });
                return;
            }

            context.Response.ContentType = "text/event-stream";
            async Task SendAsync(object chunk)
            {
                await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(chunk)}\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
            var words = reply.Split(' ');
            for (var i = 0; i < words.Length; i++)
            {
                var delta = i == 0 ? (object)new { role = "assistant", content = words[i] } : new { content = " " + words[i] };
                await SendAsync(new { id, @object = "chat.completion.chunk", created, model, choices = new[] { new { index = 0, delta, finish_reason = (string?)null } } });
                await Task.Delay(25, context.RequestAborted); // slow enough to watch the answer arrive
            }
            await SendAsync(new { id, @object = "chat.completion.chunk", created, model, choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } } });
            if (body["stream_options"]?["include_usage"]?.GetValue<bool>() == true)
            {
                await SendAsync(new { id, @object = "chat.completion.chunk", created, model, choices = Array.Empty<object>(), usage });
            }
            await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted);
        });
        return app;
    }

    private static Task WriteErrorAsync(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = new { message, type = "invalid_request_error", code } });
    }
}
