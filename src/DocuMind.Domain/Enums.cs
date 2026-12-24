namespace DocuMind.Domain;

public enum AiProviderKind
{
    OpenAI = 0,
    AzureOpenAI = 1,
    OpenAICompatible = 2,
}

public enum CapabilityStatus
{
    Untested = 0,
    Working = 1,
    Failed = 2,
}

public enum DocumentStatus
{
    Uploaded = 0,
    Queued = 1,
    Processing = 2,
    Completed = 3,
    Failed = 4,
    Cancelled = 5,

    /// <summary>Tombstone. The document is invisible everywhere and its removal will be completed or resumed.</summary>
    Deleting = 6,
}

public enum JobStatus
{
    Queued = 0,
    Processing = 1,
    Completed = 2,
    Failed = 3,
    Cancelled = 4,
}

public enum MessageRole
{
    User = 0,
    Assistant = 1,
}

public enum MessageStatus
{
    Completed = 0,

    /// <summary>The user stopped generation; the content is partial.</summary>
    Stopped = 1,
    Failed = 2,
}

public enum AiOperation
{
    Chat = 0,
    QueryRewrite = 1,
    DocumentEmbedding = 2,
    QueryEmbedding = 3,
    ConnectionTest = 4,
}
