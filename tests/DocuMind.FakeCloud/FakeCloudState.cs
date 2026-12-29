using System.Collections.Concurrent;

namespace DocuMind.FakeCloud;

public sealed class FakeFile
{
    public required string Id { get; init; }

    /// <summary>The id of a folder, or null for the top folder.</summary>
    public string? Parent { get; init; }
    public required string Name { get; set; }
    public byte[] Content { get; set; } = [];
    public int Revision { get; set; } = 1;
    public bool IsFolder { get; init; }

    /// <summary>Google Drive only: a Google Doc, which has to be exported.</summary>
    public bool IsGoogleDoc { get; init; }
}

public sealed record FakeRequest(string Host, string Path, string Query, string? Authorization, string Body);

/// <summary>What the stand-in services contain and how they misbehave. Tests change it while the server runs.</summary>
public sealed class FakeCloudState
{
    public const string ClientId = "test-client";
    public const string ClientSecret = "test-secret";
    public const string AccountName = "alice@cloud.example";

    private int _counter;

    public ConcurrentDictionary<string, FakeFile> Files { get; } = new();
    public ConcurrentQueue<FakeRequest> Requests { get; } = new();

    /// <summary>Authorization codes with the PKCE challenge and the address they were issued for.</summary>
    internal ConcurrentDictionary<string, (string Challenge, string RedirectUri)> Codes { get; } = new();
    public ConcurrentDictionary<string, bool> AccessTokens { get; } = new();
    public ConcurrentDictionary<string, bool> RefreshTokens { get; } = new();

    public int PageSize { get; set; } = 100;

    /// <summary>Microsoft does this: every refresh returns a new refresh token. Here the old one also stops working.</summary>
    public bool RotateRefreshTokens { get; set; }

    /// <summary>Given instead of the requested permissions, as when the user leaves out a checkbox.</summary>
    public string? GrantedScope { get; set; }

    /// <summary>How many of the next service calls are answered with this status.</summary>
    public (int Count, int Status, int RetryAfterSeconds) Trouble { get; set; }

    /// <summary>Closes the connection halfway through a download.</summary>
    public bool BreakDownloads { get; set; }

    /// <summary>Sends OneDrive downloads to this address instead.</summary>
    public string? DownloadRedirect { get; set; }

    /// <summary>Answers OneDrive downloads with the file itself, as Microsoft has announced for April 2027.</summary>
    public bool DirectDownloads { get; set; }

    public string NewToken(string prefix) => $"{prefix}-{Interlocked.Increment(ref _counter)}-{Guid.NewGuid():N}";

    public FakeFile AddFolder(string? parent, string name, string? id = null) => Add(new FakeFile { Id = id ?? name, Parent = parent, Name = name, IsFolder = true });

    /// <summary>Adds a file, and its folder if that does not exist yet.</summary>
    public FakeFile AddFile(string? parent, string name, byte[] content, bool googleDoc = false)
    {
        if (parent != null && !Files.ContainsKey(parent))
        {
            AddFolder(null, parent);
        }
        return Add(new FakeFile { Id = $"file{Interlocked.Increment(ref _counter)}", Parent = parent, Name = name, Content = content, IsGoogleDoc = googleDoc });
    }

    public void Change(FakeFile file, byte[] content)
    {
        file.Content = content;
        file.Revision++;
    }

    private FakeFile Add(FakeFile file) => Files[file.Id] = file;
}
