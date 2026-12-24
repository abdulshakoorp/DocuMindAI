using DocuMind.Infrastructure;

// Runs the document queue as its own process. Set Processing:RunInWebProcess to false in the web app when using it,
// and point both at the same Storage:RootPath.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDocuMind(builder.Configuration);
builder.Services.AddDocuMindLogging("worker");
builder.Services.AddDocumentProcessing();
builder.Build().Run();
