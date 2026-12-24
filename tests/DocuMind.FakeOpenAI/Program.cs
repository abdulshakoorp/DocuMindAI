namespace DocuMind.FakeOpenAI;

/// <summary>Runs the stand-in provider on its own, for trying DocuMind without an API key.</summary>
internal static class FakeOpenAiProgram
{
    private static Task Main(string[] args) => FakeOpenAiApp.Build(args).RunAsync();
}
