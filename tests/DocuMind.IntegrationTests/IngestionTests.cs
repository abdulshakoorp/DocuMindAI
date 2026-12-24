using System.Text;
using DocuMind.Application.Common;
using DocuMind.Application.Retrieval;
using DocuMind.Domain;
using DocuMind.IntegrationTests.Support;
using DocuMind.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace DocuMind.IntegrationTests;

public sealed class IngestionTests : IAsyncLifetime
{
    private TestApp _app = default!;

    public async ValueTask InitializeAsync() => _app = await TestApp.CreateAsync(("Processing:BatchSize", "5"), ("Rag:ChunkSizeTokens", "100"), ("Rag:ChunkOverlapTokens", "10"));

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private static string LongText(int paragraphs) => string.Join("\n\n",
        Enumerable.Range(1, paragraphs).Select(i => $"Paragraph {i}. Policy item {i} states that request type {i} needs approval level {i % 7} within {i % 30 + 1} working days."));

    private Task<int> ChunkCountAsync(Guid documentId) => _app.QueryAsync(db => db.DocumentChunks.CountAsync(c => c.DocumentId == documentId));

    [Fact]
    public async Task An_uploaded_document_is_queued_then_indexed_through_the_vector_store()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);

        var uploaded = await _app.UploadAsync(userId, kb, "handbook.md", Sample.Handbook);

        Assert.Equal(DocumentStatus.Queued, uploaded.Status);
        Assert.False(uploaded.IsSearchable);
        Assert.Equal("Markdown", uploaded.Format);

        Assert.Equal(1, await _app.RunJobsAsync());

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Completed, document.Status);
        Assert.True(document.IsSearchable);
        Assert.True(document.ChunkCount > 1);
        Assert.Equal("fake-embedding", document.EmbeddingModel);
        Assert.Equal(document.ChunkCount, await ChunkCountAsync(document.Id));
        Assert.Equal(document.ChunkCount, await _app.Vectors.CountByDocumentAsync(userId, document.Id));

        var chunks = (await _app.Documents.ListChunksAsync(userId, document.Id, 0, 50)).Chunks;
        Assert.Contains(chunks, c => c.Heading == "Employee Handbook > 2 Overtime" && c.Content.Contains("1.5 times"));
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Order));
    }

    [Fact]
    public async Task The_source_file_is_stored_on_disk_apart_from_its_metadata()
    {
        var (userId, _, document) = await _app.SeedAsync("handbook.md", Sample.Handbook);

        var stored = Directory.GetFiles(Path.Combine(_app.Root, "files"), "*", SearchOption.AllDirectories);
        Assert.Single(stored);
        Assert.Equal(Sample.Handbook, await File.ReadAllTextAsync(stored[0]));
        Assert.DoesNotContain("handbook", Path.GetFileName(stored[0])); // the user's file name is never used as a path

        var content = await _app.Documents.OpenAsync(userId, document.Id);
        await using var stream = content.Stream;
        Assert.Equal(Sample.Handbook, await new StreamReader(stream).ReadToEndAsync());
        Assert.Equal("handbook.md", content.FileName);
    }

    [Fact]
    public async Task A_large_document_is_written_in_batches_and_ends_fully_indexed()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);

        var uploaded = await _app.UploadAsync(userId, kb, "policies.txt", LongText(1500));
        await _app.RunJobsAsync();

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Completed, document.Status);
        Assert.True(document.ChunkCount > 300, $"{document.ChunkCount} chunks");
        Assert.Equal((JobStatus.Completed, 100, document.ChunkCount), await _app.QueryAsync(async db =>
        {
            var job = await db.DocumentProcessingJobs.SingleAsync(j => j.DocumentId == uploaded.Id);
            return (job.Status, job.ProgressPercent, job.ChunksProcessed);
        }));
        Assert.Equal(document.ChunkCount, await _app.Vectors.CountByDocumentAsync(userId, document.Id));
        Assert.True(_app.Ai.EmbeddingCalls >= document.ChunkCount / 5, "one embedding request per batch");
        Assert.Equal(document.ChunkCount, _app.Ai.EmbeddedTexts);
    }

    [Fact]
    public async Task A_pdf_keeps_its_page_numbers()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        var pdf = SampleFiles.Pdf(["Leave policy", "Employees receive 25 days of annual leave."], ["Overtime policy", "Overtime is paid at 1.5 times the normal rate."]);

        var uploaded = await _app.UploadAsync(userId, kb, "policies.pdf", pdf);
        await _app.RunJobsAsync();

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal((DocumentStatus.Completed, 2), (document.Status, document.PageCount));
        var chunks = (await _app.Documents.ListChunksAsync(userId, document.Id, 0, 50)).Chunks;
        Assert.Contains(chunks, c => c.Content.Contains("Overtime is paid") && c.PageEnd == 2);
        Assert.Contains(chunks, c => c.Content.Contains("25 days") && c.PageStart == 1);
    }

    [Fact]
    public async Task The_same_content_cannot_be_uploaded_twice_to_one_knowledge_base()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        await _app.UploadAsync(userId, kb, "handbook.md", Sample.Handbook);

        var error = await Assert.ThrowsAsync<ConflictException>(() => _app.UploadAsync(userId, kb, "copy of handbook.md", Sample.Handbook));

        Assert.Contains("identical to \"handbook.md\"", error.Message);
        Assert.Single(await _app.Documents.ListAsync(userId, kb));
        Assert.Single(Directory.GetFiles(Path.Combine(_app.Root, "files"), "*", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(Path.Combine(_app.Root, "staging")));

        // The same content is fine elsewhere: in another knowledge base, or for another user.
        await _app.UploadAsync(userId, await _app.CreateKnowledgeBaseAsync(userId, "Other"), "handbook.md", Sample.Handbook);
        var bob = await _app.CreateUserAsync("bob");
        await _app.UploadAsync(bob, await _app.CreateKnowledgeBaseAsync(bob), "handbook.md", Sample.Handbook);
    }

    [Theory]
    [InlineData("tool.exe", "MZ\u0090\u0000")]
    [InlineData("sheet.xlsx", "PK\u0003\u0004")]
    [InlineData("page.html", "<html></html>")]
    [InlineData("noextension", "text")]
    public async Task Unsupported_formats_are_rejected(string name, string content)
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);

        var error = await Assert.ThrowsAsync<ValidationException>(() => _app.UploadAsync(userId, kb, name, content));

        Assert.Contains("not a supported type", error.Message);
        Assert.Empty(await _app.Documents.ListAsync(userId, kb));
    }

    [Theory]
    [InlineData("fake.pdf", "This is plain text, not a PDF.")]
    [InlineData("fake.docx", "%PDF-1.7 not a Word file")]
    [InlineData("binary.txt", "abc\u0000\u0000\u0000\u0001\u0002def\u0000\u0000")]
    public async Task A_file_whose_content_does_not_match_its_extension_is_rejected(string name, string content)
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);

        var error = await Assert.ThrowsAsync<ValidationException>(() => _app.UploadAsync(userId, kb, name, content));

        Assert.Contains("is not a valid", error.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_app.Root, "staging")));
    }

    [Fact]
    public async Task Empty_and_oversized_files_are_rejected()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);

        Assert.Contains("is empty", (await Assert.ThrowsAsync<ValidationException>(() => _app.UploadAsync(userId, kb, "empty.txt", ""))).Message);
        var tooLarge = await Assert.ThrowsAsync<ValidationException>(() => _app.UploadAsync(userId, kb, "big.txt", new byte[5 * 1024 * 1024 + 1]));
        Assert.Contains("5 MB", tooLarge.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_app.Root, "staging")));
    }

    [Fact]
    public async Task A_corrupt_file_fails_with_a_reason_and_is_never_marked_completed()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        var corrupt = Encoding.Latin1.GetBytes("%PDF-1.7\n1 0 obj\n<< /Type /Catalog >>\nthis is where the file was cut off");

        var uploaded = await _app.UploadAsync(userId, kb, "corrupt.pdf", corrupt);
        Assert.Equal(1, await _app.RunJobsAsync()); // not retried: trying again cannot help

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Failed, document.Status);
        Assert.False(document.IsSearchable);
        Assert.Contains("damaged", document.StatusMessage);
        Assert.Equal(0, await ChunkCountAsync(document.Id));
        Assert.Equal(0, _app.Ai.EmbeddingCalls);
    }

    [Fact]
    public async Task A_file_without_readable_text_fails_instead_of_completing_empty()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);

        var scan = await _app.UploadAsync(userId, kb, "scan.pdf", SampleFiles.Pdf(Array.Empty<string>()));
        var blank = await _app.UploadAsync(userId, kb, "blank.txt", " \n\n \t\n");
        await _app.RunJobsAsync();

        var scanned = await _app.Documents.GetAsync(userId, scan.Id);
        Assert.Equal(DocumentStatus.Failed, scanned.Status);
        Assert.Contains("OCR", scanned.StatusMessage);
        Assert.Equal(DocumentStatus.Failed, (await _app.Documents.GetAsync(userId, blank.Id)).Status);
    }

    [Fact]
    public async Task A_temporary_provider_failure_is_retried()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        _app.Ai.EmbeddingFailure = call => call <= 2 ? new AiProviderException(AiFailure.RateLimited, "The AI provider is rate limiting requests.") : null;

        var uploaded = await _app.UploadAsync(userId, kb, "handbook.md", Sample.Handbook);
        Assert.Equal(1, await _app.RunJobsAsync(max: 1));

        var waiting = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Queued, waiting.Status);
        Assert.Contains("Retrying automatically", waiting.StatusMessage);

        Assert.Equal(2, await _app.RunJobsAsync());

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Completed, document.Status);
        Assert.Equal(document.ChunkCount, await _app.Vectors.CountByDocumentAsync(userId, document.Id));
        Assert.Equal(3, await _app.QueryAsync(db => db.DocumentProcessingJobs.Where(j => j.DocumentId == uploaded.Id).Select(j => j.Attempt).SingleAsync()));
    }

    [Fact]
    public async Task Repeated_timeouts_end_in_failure_and_leave_no_partial_index()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        // The first batch of every attempt succeeds, the second one times out.
        _app.Ai.EmbeddingFailure = call => call % 2 == 0 ? new AiProviderException(AiFailure.Timeout, "The AI provider did not answer in time.") : null;

        var uploaded = await _app.UploadAsync(userId, kb, "policies.txt", LongText(60));
        Assert.Equal(4, await _app.RunJobsAsync()); // Processing:MaxAttempts

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Failed, document.Status);
        Assert.Contains("did not answer in time", document.StatusMessage);
        Assert.False(document.IsSearchable);
        Assert.Equal(0, await ChunkCountAsync(document.Id));
        Assert.Equal(0, await _app.Vectors.CountByDocumentAsync(userId, document.Id));
    }

    [Fact]
    public async Task An_invalid_api_key_fails_at_once_with_a_clear_message()
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        await _app.Providers.SaveAsync(userId, new() { Name = "Bad", ApiKey = FakeAiClientFactory.InvalidKey, ChatModel = "fake-chat", EmbeddingModel = "fake-embedding" });
        var kb = await _app.CreateKnowledgeBaseAsync(userId);

        var uploaded = await _app.UploadAsync(userId, kb, "handbook.md", Sample.Handbook);
        Assert.Equal(1, await _app.RunJobsAsync());

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Failed, document.Status);
        Assert.Contains("API key", document.StatusMessage);
        Assert.DoesNotContain(FakeAiClientFactory.InvalidKey, document.StatusMessage);
    }

    [Fact]
    public async Task Without_an_embedding_model_a_document_is_indexed_for_keyword_search_only()
    {
        var userId = await _app.CreateUserAsync(withAi: false);
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        var uploaded = await _app.UploadAsync(userId, kb, "handbook.md", Sample.Handbook);
        await _app.RunJobsAsync();

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Completed, document.Status);
        Assert.True(document.IsSearchable);
        Assert.True(document.ChunkCount > 0);
        Assert.Null(document.EmbeddingModel);
        Assert.Equal(0, _app.Ai.EmbeddingCalls);
        Assert.Equal(0, await _app.Vectors.CountByDocumentAsync(userId, uploaded.Id));
        Assert.NotEmpty(await _app.Get<IKeywordSearch>().SearchAsync(userId, [kb], "overtime", 10, CancellationToken.None));

        // An embedding model added later is used from the next processing run.
        await _app.Providers.SaveAsync(userId, new() { Name = "Test", ApiKey = "sk-test-1234567890abcd", ChatModel = "fake-chat", EmbeddingModel = "fake-embedding" });
        await _app.Documents.ReprocessAsync(userId, uploaded.Id);
        await _app.RunJobsAsync();

        document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Completed, document.Status);
        Assert.Equal("fake-embedding", document.EmbeddingModel);
        Assert.Equal(document.ChunkCount, await _app.Vectors.CountByDocumentAsync(userId, uploaded.Id));
    }

    [Fact]
    public async Task Reprocessing_without_an_embedding_model_removes_the_old_vectors()
    {
        var (userId, _, seeded) = await _app.SeedAsync("handbook.md", Sample.Handbook);
        Assert.Equal(seeded.ChunkCount, await _app.Vectors.CountByDocumentAsync(userId, seeded.Id));

        var provider = Assert.Single(await _app.Providers.ListAsync(userId));
        await _app.Providers.SaveAsync(userId, new() { Id = provider.Id, Name = provider.Name, ChatModel = "fake-chat", EmbeddingModel = null });
        await _app.Documents.ReprocessAsync(userId, seeded.Id);
        await _app.RunJobsAsync();

        var document = await _app.Documents.GetAsync(userId, seeded.Id);
        Assert.Equal(DocumentStatus.Completed, document.Status);
        Assert.Null(document.EmbeddingModel);
        Assert.Equal(0, await _app.Vectors.CountByDocumentAsync(userId, seeded.Id));
    }

    [Fact]
    public async Task Processing_can_be_cancelled_before_it_starts()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        var uploaded = await _app.UploadAsync(userId, kb, "handbook.md", Sample.Handbook);

        await _app.Documents.CancelProcessingAsync(userId, uploaded.Id);

        Assert.Equal(0, await _app.RunJobsAsync());
        Assert.Equal(DocumentStatus.Cancelled, (await _app.Documents.GetAsync(userId, uploaded.Id)).Status);
    }

    [Fact]
    public async Task Processing_can_be_cancelled_while_it_runs()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        var uploaded = await _app.UploadAsync(userId, kb, "policies.txt", LongText(60));
        _app.Ai.EmbeddingFailure = call =>
        {
            if (call == 2)
            {
                _app.Documents.CancelProcessingAsync(userId, uploaded.Id).GetAwaiter().GetResult();
            }
            return null;
        };

        await _app.RunJobsAsync();

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Cancelled, document.Status);
        Assert.Equal(0, await ChunkCountAsync(document.Id));
        Assert.Equal(0, await _app.Vectors.CountByDocumentAsync(userId, document.Id));
        Assert.True(_app.Ai.EmbeddingCalls <= 3, "the job stops soon after it is cancelled");
    }

    [Fact]
    public async Task A_job_abandoned_by_a_crashed_worker_is_picked_up_again_after_its_lease_expires()
    {
        var userId = await _app.CreateUserAsync();
        var kb = await _app.CreateKnowledgeBaseAsync(userId);
        var uploaded = await _app.UploadAsync(userId, kb, "handbook.md", Sample.Handbook);

        var crashed = await _app.Queue.ClaimNextAsync("worker-that-crashes", CancellationToken.None);
        Assert.NotNull(crashed);
        Assert.Null(await _app.Queue.ClaimNextAsync("other-worker", CancellationToken.None)); // one worker per job

        _app.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(1, await _app.RunJobsAsync());

        var document = await _app.Documents.GetAsync(userId, uploaded.Id);
        Assert.Equal(DocumentStatus.Completed, document.Status);

        // If the first worker was only slow, not dead, it can no longer write anything.
        await using var db = await _app.Get<DocuMind.Application.Abstractions.IAppDbContextFactory>().CreateAsync(CancellationToken.None);
        Assert.False(await _app.Queue.FinishAsync(db, crashed, JobStatus.Failed, "late", CancellationToken.None));
        await _app.Get<DocuMind.Application.Ingestion.DocumentProcessor>().ProcessAsync(crashed, CancellationToken.None);
        Assert.Equal(DocumentStatus.Completed, (await _app.Documents.GetAsync(userId, uploaded.Id)).Status);
        Assert.Equal(document.ChunkCount, await _app.Vectors.CountByDocumentAsync(userId, document.Id));
    }

    [Fact]
    public async Task Reprocessing_replaces_the_index_without_duplicates_and_keeps_the_old_one_usable_meanwhile()
    {
        var (userId, kb, first) = await _app.SeedAsync("handbook.md", Sample.Handbook);
        var oldChunks = (await _app.Documents.ListChunksAsync(userId, first.Id, 0, 50)).Chunks.Select(c => c.Id).ToList();

        await _app.Documents.ReprocessAsync(userId, first.Id);

        var during = await _app.Documents.GetAsync(userId, first.Id);
        Assert.Equal(DocumentStatus.Queued, during.Status);
        Assert.True(during.IsSearchable);
        Assert.Contains("1.5 times", (await _app.AskAsync(userId, kb, "How is overtime paid?")).Answer.Content);

        await _app.RunJobsAsync();

        var after = await _app.Documents.GetAsync(userId, first.Id);
        Assert.Equal((DocumentStatus.Completed, first.ChunkCount), (after.Status, after.ChunkCount));
        Assert.Equal(first.ChunkCount, await ChunkCountAsync(first.Id));
        Assert.Equal(first.ChunkCount, await _app.Vectors.CountByDocumentAsync(userId, first.Id));
        var newChunks = (await _app.Documents.ListChunksAsync(userId, first.Id, 0, 50)).Chunks.Select(c => c.Id).ToList();
        Assert.Empty(newChunks.Intersect(oldChunks));
    }

    [Fact]
    public async Task A_failed_reprocess_keeps_the_previous_index()
    {
        var (userId, kb, first) = await _app.SeedAsync("handbook.md", Sample.Handbook);
        _app.Ai.EmbeddingFailure = _ => new AiProviderException(AiFailure.Authentication, "The AI provider rejected the API key.");

        await _app.Documents.ReprocessAsync(userId, first.Id);
        await _app.RunJobsAsync();

        var document = await _app.Documents.GetAsync(userId, first.Id);
        Assert.Equal(DocumentStatus.Failed, document.Status);
        Assert.True(document.IsSearchable);
        Assert.Equal(first.ChunkCount, await _app.Vectors.CountByDocumentAsync(userId, first.Id));

        _app.Ai.EmbeddingFailure = null;
        Assert.Contains("1.5 times", (await _app.AskAsync(userId, kb, "How is overtime paid?")).Answer.Content);
    }

    [Fact]
    public async Task Replacing_a_document_adds_a_version_and_swaps_the_index_when_the_new_one_is_ready()
    {
        var (userId, kb, first) = await _app.SeedAsync("handbook.md", Sample.Handbook);
        var revised = Sample.Handbook.Replace("1.5 times", "1.75 times");

        var replaced = await _app.UploadAsync(userId, kb, "handbook-2027.md", revised, replace: first.Id);

        Assert.Equal((first.Id, 2, "handbook-2027.md"), (replaced.Id, replaced.VersionNumber, replaced.Name));
        Assert.Contains("1.5 times", (await _app.AskAsync(userId, kb, "How is overtime paid?")).Answer.Content);

        await _app.RunJobsAsync();

        var answer = (await _app.AskAsync(userId, kb, "How is overtime paid?")).Answer;
        Assert.Contains("1.75 times", answer.Content);
        Assert.Equal(2, answer.Citations[0].VersionNumber);
        Assert.Equal([2, 1], (await _app.Documents.ListVersionsAsync(userId, first.Id)).Select(v => v.VersionNumber));
        await using var original = (await _app.Documents.OpenAsync(userId, first.Id, versionNumber: 1)).Stream;
        Assert.Contains("1.5 times", await new StreamReader(original).ReadToEndAsync());
        Assert.Single(await _app.Documents.ListAsync(userId, kb));
        Assert.Equal(await ChunkCountAsync(first.Id), await _app.Vectors.CountByDocumentAsync(userId, first.Id));
    }

    [Fact]
    public async Task Deleting_a_document_removes_its_files_chunks_vectors_and_citation_excerpts()
    {
        var (userId, kb, document) = await _app.SeedAsync("handbook.md", Sample.Handbook);
        var other = await _app.UploadAsync(userId, kb, "other.txt", "Parking permits are issued by the facilities team.");
        await _app.RunJobsAsync();
        var (answer, _) = await _app.AskAsync(userId, kb, "How is overtime paid?");
        Assert.NotNull(answer.Citations[0].Excerpt);
        var conversation = (await _app.Conversations.ListAsync(userId)).Single();

        await _app.Documents.DeleteAsync(userId, document.Id);

        await Assert.ThrowsAsync<NotFoundException>(() => _app.Documents.GetAsync(userId, document.Id));
        Assert.Equal(0, await _app.Vectors.CountByDocumentAsync(userId, document.Id));
        Assert.Equal(0, await ChunkCountAsync(document.Id));
        Assert.Equal(0, await _app.QueryAsync(db => db.DocumentVersions.CountAsync(v => v.DocumentId == document.Id)));
        Assert.Equal(0, await _app.QueryAsync(db => db.DocumentProcessingJobs.CountAsync(j => j.DocumentId == document.Id)));
        Assert.Single(Directory.GetFiles(Path.Combine(_app.Root, "files"), "*", SearchOption.AllDirectories)); // only other.txt

        // The conversation stays readable, but no text of the deleted document remains in it.
        var citation = (await _app.Conversations.GetAsync(userId, conversation.Id)).Messages[1].Citations[0];
        Assert.Equal((null, null, null, "handbook.md"), (citation.DocumentId, citation.ChunkId, citation.Excerpt, citation.DocumentName));

        // Nothing of it can be retrieved any more, and the other document is untouched.
        Assert.Equal(DocuMind.Application.Chat.PromptBuilder.NotFoundAnswer, (await _app.AskAsync(userId, kb, "How is overtime paid?")).Answer.Content);
        Assert.Equal(1, await _app.Vectors.CountByDocumentAsync(userId, other.Id));
    }

    [Fact]
    public async Task An_interrupted_deletion_is_finished_by_the_maintenance_sweep()
    {
        var (userId, _, document) = await _app.SeedAsync("handbook.md", Sample.Handbook);
        // What a crash right after the first step of DeleteAsync leaves behind.
        await _app.QueryAsync(db => db.Documents.Where(d => d.Id == document.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DocumentStatus.Deleting)));

        await Assert.ThrowsAsync<NotFoundException>(() => _app.Documents.GetAsync(userId, document.Id)); // already hidden
        await _app.Documents.ResumeDeletionsAsync();

        Assert.Equal(0, await _app.QueryAsync(db => db.Documents.CountAsync()));
        Assert.Equal(0, await _app.Vectors.CountByDocumentAsync(userId, document.Id));
        Assert.Empty(Directory.GetFiles(Path.Combine(_app.Root, "files"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Deleting_a_knowledge_base_deletes_its_documents()
    {
        var (userId, kb, document) = await _app.SeedAsync("handbook.md", Sample.Handbook);

        await _app.KnowledgeBases.DeleteAsync(userId, kb);

        Assert.Empty(await _app.KnowledgeBases.ListAsync(userId));
        Assert.Equal(0, await _app.Vectors.CountByDocumentAsync(userId, document.Id));
        Assert.Equal(0, await _app.QueryAsync(db => db.DocumentChunks.CountAsync()));
        Assert.Empty(Directory.GetFiles(Path.Combine(_app.Root, "files"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Another_user_cannot_read_change_or_delete_a_document()
    {
        var (alice, kb, document) = await _app.SeedAsync("handbook.md", Sample.Handbook);
        var bob = await _app.CreateUserAsync("bob");
        var bobKb = await _app.CreateKnowledgeBaseAsync(bob);

        await Assert.ThrowsAsync<NotFoundException>(() => _app.Documents.GetAsync(bob, document.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.Documents.OpenAsync(bob, document.Id));
        Assert.Empty((await _app.Documents.ListChunksAsync(bob, document.Id, 0, 10)).Chunks);
        Assert.Empty(await _app.Documents.ListVersionsAsync(bob, document.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.Documents.ReprocessAsync(bob, document.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.Documents.CancelProcessingAsync(bob, document.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.Documents.DeleteAsync(bob, document.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.UploadAsync(bob, kb, "mine.txt", "Uploaded into someone else's knowledge base."));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.UploadAsync(bob, bobKb, "mine.txt", "Replacing someone else's document.", replace: document.Id));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.KnowledgeBases.GetAsync(bob, kb));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.KnowledgeBases.DeleteAsync(bob, kb));
        await Assert.ThrowsAsync<NotFoundException>(() => _app.KnowledgeBases.SaveAsync(bob, kb, "Renamed", null));
        Assert.Empty(await _app.Documents.ListAsync(bob, kb));

        var untouched = await _app.Documents.GetAsync(alice, document.Id);
        Assert.Equal((DocumentStatus.Completed, "handbook.md"), (untouched.Status, untouched.Name));
        Assert.Equal(document.ChunkCount, await _app.Vectors.CountByDocumentAsync(alice, document.Id));
    }
}
