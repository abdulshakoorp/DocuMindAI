using DocuMind.Application.Cloud;

namespace DocuMind.Web.Components.Shared;

/// <summary>The files a user picked from one cloud storage service.</summary>
public sealed record CloudSelection(string Provider, IReadOnlyList<CloudEntry> Files);
