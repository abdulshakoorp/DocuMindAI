using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using DocuMind.Application.Abstractions;
using DocuMind.Application.Ai;
using DocuMind.Application.Common;
using DocuMind.Application.Preferences;
using DocuMind.Application.Retrieval;
using DocuMind.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocuMind.Application.Chat;

public abstract record ChatEvent;

public sealed record ChatStarted(Guid ConversationId, string Title, MessageView UserMessage) : ChatEvent;

public sealed record ChatStatusChanged(string Status) : ChatEvent;

public sealed record ChatToken(string Text) : ChatEvent;

/// <summary>The stored answer. Replaces the streamed text, because citations are validated only once the answer is complete.</summary>
public sealed record ChatCompleted(MessageView Message) : ChatEvent;

public sealed record ChatRequest(Guid? ConversationId, IReadOnlyCollection<Guid> KnowledgeBaseIds, bool AllowGeneralKnowledge, string Question);

/// <summary>Limits questions per user. Chat runs over a WebSocket, which HTTP rate limiting does not cover.</summary>
public sealed class ChatRateLimiter(IOptions<RagOptions> options) : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> _limiter = PartitionedRateLimiter.Create<Guid, Guid>(user =>
        RateLimitPartition.GetSlidingWindowLimiter(user, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = options.Value.MaxQuestionsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
        }));

    public void Acquire(Guid userId)
    {
        using var lease = _limiter.AttemptAcquire(userId);
        if (!lease.IsAcquired)
        {
            throw new RateLimitedException("You are asking questions very quickly. Wait a moment and try again.");
        }
    }

    public void Dispose() => _limiter.Dispose();
}

public sealed class ChatService(
    IAppDbContextFactory contexts,
    AiGateway ai,
    RetrievalService retrieval,
    PreferencesService preferences,
    PromptBuilder prompts,
    ChatRateLimiter limiter,
    IOptionsMonitor<RagOptions> options,
    TimeProvider time,
    ILogger<ChatService> logger)
{
    public const int MaxQuestionLength = 8000;
    private const int MaxExcerptLength = 1500;

    private sealed record Turn(Guid OwnerId, Guid ConversationId, IReadOnlyList<Guid> KnowledgeBaseIds, bool AllowGeneralKnowledge,
        string Question, int AnswerSequence, IReadOnlyList<HistoryMessage> History, ResolvedModel Chat, ResolvedModel? Embedding, UserPreferences Preferences);

    /// <summary>Asks a question. Cancelling the token stops generation and keeps the partial answer.</summary>
    public IAsyncEnumerable<ChatEvent> SendAsync(Guid ownerId, ChatRequest request, CancellationToken ct = default) =>
        Run((events, token) => SendCoreAsync(ownerId, request, events, token), ct);

    /// <summary>Answers the last question of a conversation again, replacing the previous answer.</summary>
    public IAsyncEnumerable<ChatEvent> RegenerateAsync(Guid ownerId, Guid conversationId, CancellationToken ct = default) =>
        Run((events, token) => RegenerateCoreAsync(ownerId, conversationId, events, token), ct);

    /// <summary>Runs the work separately from the reader, so an answer is stored even if the reader stops listening.</summary>
    private static async IAsyncEnumerable<ChatEvent> Run(Func<ChannelWriter<ChatEvent>, CancellationToken, Task> work, [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<ChatEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var producer = Task.Run(async () =>
        {
            try
            {
                await work(channel.Writer, ct);
                channel.Writer.Complete();
            }
            catch (Exception ex)
            {
                channel.Writer.Complete(ex);
            }
        }, CancellationToken.None);

        // Not passing ct here lets the final ChatCompleted event through after the user presses Stop.
        await foreach (var item in channel.Reader.ReadAllAsync(CancellationToken.None))
        {
            yield return item;
        }
        await producer;
    }

    private async Task SendCoreAsync(Guid ownerId, ChatRequest request, ChannelWriter<ChatEvent> events, CancellationToken ct)
    {
        var question = request.Question.Trim();
        if (question.Length == 0)
        {
            throw new ValidationException("Enter a question.");
        }
        if (question.Length > MaxQuestionLength)
        {
            throw new ValidationException($"Questions can have up to {MaxQuestionLength:N0} characters.");
        }
        limiter.Acquire(ownerId);
        var (chat, embedding) = await ResolveModelsAsync(ownerId, ct);
        var prefs = await preferences.GetAsync(ownerId, ct);

        await using var db = await contexts.CreateAsync(ct);
        var requested = request.KnowledgeBaseIds.Distinct().ToList();
        var allowed = await db.KnowledgeBases.Where(k => k.OwnerId == ownerId && requested.Contains(k.Id)).Select(k => k.Id).ToListAsync(ct);
        if (requested.Count == 0)
        {
            throw new ValidationException("Select at least one knowledge base.");
        }
        if (allowed.Count != requested.Count)
        {
            throw new NotFoundException("The knowledge base");
        }

        var now = time.GetUtcNow().UtcDateTime;
        Conversation conversation;
        List<HistoryMessage> history = [];
        var sequence = 0;
        if (request.ConversationId is { } id)
        {
            conversation = await db.Conversations.Include(c => c.KnowledgeBases).FirstOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId, ct)
                ?? throw new NotFoundException("The conversation");
            history = await LoadHistoryAsync(db, ownerId, id, int.MaxValue, ct);
            var last = await db.ConversationMessages.Where(m => m.ConversationId == id).OrderByDescending(m => m.Sequence)
                .Select(m => new { m.Sequence, m.Role }).FirstOrDefaultAsync(ct);
            // A last question without an answer is still being answered, for example after a page reload. Its answer needs the next place.
            sequence = last is null ? 0 : last.Sequence + (last.Role == MessageRole.User ? 2 : 1);
        }
        else
        {
            conversation = new Conversation { OwnerId = ownerId, Title = Text.Truncate(question.ReplaceLineEndings(" "), 60) };
            db.Conversations.Add(conversation);
        }
        conversation.AllowGeneralKnowledge = request.AllowGeneralKnowledge;
        conversation.LastMessageAtUtc = now;
        foreach (var removed in conversation.KnowledgeBases.Where(k => !allowed.Contains(k.KnowledgeBaseId)).ToList())
        {
            conversation.KnowledgeBases.Remove(removed);
        }
        foreach (var added in allowed.Where(k => conversation.KnowledgeBases.All(existing => existing.KnowledgeBaseId != k)))
        {
            conversation.KnowledgeBases.Add(new ConversationKnowledgeBase { KnowledgeBaseId = added });
        }
        var message = new ConversationMessage { OwnerId = ownerId, ConversationId = conversation.Id, Sequence = sequence, Role = MessageRole.User, Content = question };
        db.ConversationMessages.Add(message);
        await SaveAsync(db, ct);
        events.TryWrite(new ChatStarted(conversation.Id, conversation.Title, ConversationService.ToView(message)));

        await AnswerAsync(new Turn(ownerId, conversation.Id, allowed, request.AllowGeneralKnowledge, question, sequence + 1, history, chat, embedding, prefs), events, ct);
    }

    private async Task RegenerateCoreAsync(Guid ownerId, Guid conversationId, ChannelWriter<ChatEvent> events, CancellationToken ct)
    {
        limiter.Acquire(ownerId);
        var (chat, embedding) = await ResolveModelsAsync(ownerId, ct);
        var prefs = await preferences.GetAsync(ownerId, ct);

        await using var db = await contexts.CreateAsync(ct);
        var conversation = await db.Conversations.AsNoTracking().Include(c => c.KnowledgeBases).FirstOrDefaultAsync(c => c.Id == conversationId && c.OwnerId == ownerId, ct)
            ?? throw new NotFoundException("The conversation");
        var question = await db.ConversationMessages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.OwnerId == ownerId && m.Role == MessageRole.User)
            .OrderByDescending(m => m.Sequence).FirstOrDefaultAsync(ct) ?? throw new NotFoundException("The question");
        if (conversation.KnowledgeBases.Count == 0)
        {
            throw new ValidationException("The knowledge base of this conversation was deleted. Select another one and ask again.");
        }
        var history = await LoadHistoryAsync(db, ownerId, conversationId, question.Sequence, ct);
        await AnswerAsync(new Turn(ownerId, conversationId, conversation.KnowledgeBases.Select(k => k.KnowledgeBaseId).ToList(), conversation.AllowGeneralKnowledge,
            question.Content, question.Sequence + 1, history, chat, embedding, prefs), events, ct);
    }

    private async Task AnswerAsync(Turn turn, ChannelWriter<ChatEvent> events, CancellationToken ct)
    {
        IReadOnlyList<RetrievedChunk> sources = [];
        var answer = new StringBuilder();
        var status = MessageStatus.Completed;
        string? failure = null;
        try
        {
            events.TryWrite(new ChatStatusChanged("Searching your documents"));
            var query = await BuildSearchQueryAsync(turn, ct);
            sources = await retrieval.SearchAsync(turn.OwnerId, turn.KnowledgeBaseIds, query, turn.Embedding, turn.Preferences, turn.ConversationId, ct);

            if (sources.Count > 0 || turn.AllowGeneralKnowledge)
            {
                events.TryWrite(new ChatStatusChanged("Writing the answer"));
                var prompt = prompts.Build(turn.Question, sources, turn.History, turn.AllowGeneralKnowledge, turn.Preferences.HistoryTokenBudget);
                await foreach (var part in ai.StreamAsync(turn.Chat, prompt, turn.Chat.Configuration.MaxOutputTokens, new UsageContext(AiOperation.Chat, turn.ConversationId), ct))
                {
                    answer.Append(part);
                    events.TryWrite(new ChatToken(part));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            status = MessageStatus.Stopped;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Answering in conversation {ConversationId} failed", turn.ConversationId);
            status = MessageStatus.Failed;
            failure = ex is AppException ? ex.Message : "Something went wrong while answering. Try again.";
        }
        var message = await StoreAnswerAsync(turn, sources, answer.ToString(), status, failure);
        events.TryWrite(new ChatCompleted(message));
    }

    private async Task<string> BuildSearchQueryAsync(Turn turn, CancellationToken ct)
    {
        var previous = turn.History.LastOrDefault(h => h.Role == MessageRole.User)?.Content;
        if (previous is null)
        {
            return turn.Question;
        }
        if (options.CurrentValue.RewriteFollowUps)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(options.CurrentValue.RewriteTimeoutSeconds));
            try
            {
                // Generous limit: reasoning models spend output tokens before writing anything.
                var rewritten = await ai.CompleteAsync(turn.Chat, prompts.BuildSearchQuery(turn.Question, turn.History), 1000, new UsageContext(AiOperation.QueryRewrite, turn.ConversationId), limit.Token);
                rewritten = rewritten.ReplaceLineEndings(" ").Trim().Trim('"');
                if (rewritten.Length is > 0 and <= 1000)
                {
                    return rewritten;
                }
            }
            catch (AiProviderException ex)
            {
                logger.LogWarning(ex, "Could not rewrite the follow-up question; combining it with the previous one instead");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Rewriting the follow-up question took longer than {Seconds} s; combining it with the previous one instead", options.CurrentValue.RewriteTimeoutSeconds);
            }
        }
        return $"{Text.Truncate(previous, 1000)}\n{turn.Question}";
    }

    /// <summary>Turns raw model output into what the user is allowed to see. Kept pure so that every grounding rule can be tested.</summary>
    internal static (string Text, IReadOnlyList<int> Citations) ApplyGrounding(string answer, int sourceCount, bool allowGeneralKnowledge, bool requireCitations, MessageStatus status)
    {
        var parsed = CitationParser.Validate(answer, sourceCount);
        if (parsed.CitedNumbers.Count > 0)
        {
            return (parsed.Text, parsed.CitedNumbers);
        }
        if (status == MessageStatus.Stopped)
        {
            // A partial answer may simply not have reached its first citation. The UI marks it as incomplete and unverified.
            return (parsed.Text, []);
        }
        if (parsed.Text.Length == 0 || SaysNotFound(parsed.Text))
        {
            return (PromptBuilder.NotFoundAnswer, []);
        }
        if (allowGeneralKnowledge)
        {
            var labelled = parsed.Text.Contains(PromptBuilder.GeneralKnowledgeLabel, StringComparison.OrdinalIgnoreCase);
            return (labelled ? parsed.Text : $"{PromptBuilder.GeneralKnowledgeLabel}\n\n{parsed.Text}", []);
        }
        return (requireCitations ? PromptBuilder.NotFoundAnswer : parsed.Text, []);
    }

    private static bool SaysNotFound(string text)
    {
        static string Key(string value) => new(value.Where(char.IsLetter).Select(char.ToLowerInvariant).ToArray());
        return Key(text) == Key(PromptBuilder.NotFoundAnswer);
    }

    private async Task<MessageView> StoreAnswerAsync(Turn turn, IReadOnlyList<RetrievedChunk> sources, string raw, MessageStatus status, string? failure)
    {
        var (text, cited) = status == MessageStatus.Failed
            ? (failure!, [])
            : ApplyGrounding(raw, sources.Count, turn.AllowGeneralKnowledge, options.CurrentValue.RequireCitations, status);

        // Stored even when the caller has gone away or pressed Stop.
        var ct = CancellationToken.None;
        await using var db = await contexts.CreateAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Conversations.AnyAsync(c => c.Id == turn.ConversationId && c.OwnerId == turn.OwnerId, ct))
        {
            throw new NotFoundException("The conversation");
        }
        // Only an answer may be replaced. If a question had this place, the unique index would reject the new row.
        var message = await db.ConversationMessages.FirstOrDefaultAsync(
            m => m.ConversationId == turn.ConversationId && m.Sequence == turn.AnswerSequence && m.Role == MessageRole.Assistant, ct);
        if (message is null)
        {
            message = new ConversationMessage { OwnerId = turn.OwnerId, ConversationId = turn.ConversationId, Sequence = turn.AnswerSequence, Role = MessageRole.Assistant, Content = "" };
            db.ConversationMessages.Add(message);
        }
        else
        {
            await db.MessageCitations.Where(c => c.MessageId == message.Id).ExecuteDeleteAsync(ct);
        }
        message.Content = text;
        message.Status = status;
        message.Model = turn.Chat.Model;
        message.IsGrounded = cited.Count > 0;

        // A document deleted while the answer was being written must not leave its text behind in a citation.
        var citedDocuments = cited.Select(n => sources[n - 1].DocumentId).Distinct().ToList();
        var present = await db.Documents.Where(d => citedDocuments.Contains(d.Id) && d.Status != DocumentStatus.Deleting).Select(d => d.Id).ToListAsync(ct);
        var citations = cited.Select(number =>
        {
            var source = sources[number - 1];
            var exists = present.Contains(source.DocumentId);
            return new MessageCitation
            {
                OwnerId = turn.OwnerId,
                MessageId = message.Id,
                Number = number,
                DocumentId = exists ? source.DocumentId : null,
                ChunkId = exists ? source.ChunkId : null,
                VersionNumber = source.VersionNumber,
                DocumentName = source.DocumentName,
                PageStart = source.PageStart,
                PageEnd = source.PageEnd,
                Section = source.Section,
                Heading = source.Heading,
                Worksheet = source.Worksheet,
                Excerpt = exists ? Text.Truncate(source.Content, MaxExcerptLength) : null,
            };
        }).ToList();
        db.MessageCitations.AddRange(citations);
        await SaveAsync(db, ct);
        await transaction.CommitAsync(ct);
        return ConversationService.ToView(message);
    }

    /// <summary>The embedding model is optional: without one, documents are searched by keywords only.</summary>
    private async Task<(ResolvedModel Chat, ResolvedModel? Embedding)> ResolveModelsAsync(Guid ownerId, CancellationToken ct)
    {
        var chat = await ai.FindChatModelAsync(ownerId, ct) ?? throw new ValidationException("No chat model is configured. Add one in Settings.");
        return (chat, await ai.FindEmbeddingModelAsync(ownerId, ct));
    }

    private static async Task<List<HistoryMessage>> LoadHistoryAsync(IAppDbContext db, Guid ownerId, Guid conversationId, int beforeSequence, CancellationToken ct)
    {
        var recent = await db.ConversationMessages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.OwnerId == ownerId && m.Sequence < beforeSequence && m.Status != MessageStatus.Failed && m.Content != "")
            .OrderByDescending(m => m.Sequence).Take(40)
            .Select(m => new { m.Role, m.Content }).ToListAsync(ct);
        recent.Reverse();
        return recent.Select(m => new HistoryMessage(m.Role, m.Content)).ToList();
    }

    private static async Task SaveAsync(IAppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
        {
            // The unique (conversation, sequence) index rejects two questions sent at the same moment.
            throw new ConflictException("This conversation was changed somewhere else. Reload it and try again.", ex);
        }
    }
}
