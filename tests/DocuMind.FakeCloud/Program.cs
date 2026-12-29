namespace DocuMind.FakeCloud;

/// <summary>Runs the stand-in services on their own, for trying cloud import without an account.</summary>
internal static class FakeCloudProgram
{
    private static Task Main(string[] args)
    {
        var cloud = new FakeCloudState();
        var folder = Path.Combine(AppContext.BaseDirectory, "samples");
        foreach (var file in Directory.GetFiles(folder).Order())
        {
            cloud.AddFile(Path.GetFileName(file).StartsWith("egypt", StringComparison.Ordinal) ? "travel" : null, Path.GetFileName(file), File.ReadAllBytes(file));
        }
        cloud.AddFile(null, "photo.jpg", [0xFF, 0xD8, 0xFF, 0xE0]);
        return FakeCloudApp.Build(args, cloud).RunAsync();
    }
}
