namespace DocuMind.Domain;

public class Conversation : OwnedEntity
{
    public required string Title { get; set; }
    public bool AllowGeneralKnowledge { get; set; }
    public DateTime LastMessageAtUtc { get; set; }
    public ICollection<ConversationKnowledgeBase> KnowledgeBases { get; } = [];
    public ICollection<ConversationMessage> Messages { get; } = [];
}

public class ConversationKnowledgeBase
{
    public Guid ConversationId { get; set; }
    public Conversation? Conversation { get; set; }
    public Guid KnowledgeBaseId { get; set; }
    public KnowledgeBase? KnowledgeBase { get; set; }
}

public class ConversationMessage : OwnedEntity
{
    public Guid ConversationId { get; set; }
    public Conversation? Conversation { get; set; }
    public int Sequence { get; set; }
    public MessageRole Role { get; set; }
    public MessageStatus Status { get; set; }
    public required string Content { get; set; }

    /// <summary>True when at least one validated citation supports the answer.</summary>
    public bool IsGrounded { get; set; }
    public string? Model { get; set; }
    public ICollection<MessageCitation> Citations { get; } = [];
}

/// <summary>
/// A validated source reference. Location fields are a snapshot, so a citation stays meaningful after its document is
/// re-indexed. The excerpt is erased when the document is deleted.
/// </summary>
public class MessageCitation : OwnedEntity
{
    public Guid MessageId { get; set; }
    public ConversationMessage? Message { get; set; }

    /// <summary>The number shown in the answer text, as in "[2]".</summary>
    public int Number { get; set; }
    public Guid? DocumentId { get; set; }
    public Guid? ChunkId { get; set; }
    public int VersionNumber { get; set; }
    public required string DocumentName { get; set; }
    public int? PageStart { get; set; }
    public int? PageEnd { get; set; }
    public string? Section { get; set; }
    public string? Heading { get; set; }
    public string? Worksheet { get; set; }
    public string? Excerpt { get; set; }
}
