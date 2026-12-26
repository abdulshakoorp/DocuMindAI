using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MimeKit;

namespace DocuMind.IntegrationTests.Support;

/// <summary>A mail server on a loopback port that keeps what it receives. It speaks just enough SMTP for a real client to deliver a message.</summary>
public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public FakeSmtpServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = AcceptAsync();
    }

    public int Port { get; }

    public ConcurrentQueue<ReceivedMail> Messages { get; } = new();

    public async Task<ReceivedMail> WaitForAsync(string recipient)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (Messages.FirstOrDefault(m => m.EnvelopeTo.Contains(recipient)) is { } mail)
            {
                return mail;
            }
            await Task.Delay(50);
        }
        throw new TimeoutException($"No message for {recipient} arrived.");
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                await ServeAsync(client);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 fake.test ESMTP");
        string from = "";
        var to = new List<string>();
        while (await reader.ReadLineAsync(_stop.Token) is { } line)
        {
            var command = line.ToUpperInvariant();
            if (command.StartsWith("MAIL FROM:", StringComparison.Ordinal))
            {
                from = Address(line);
            }
            else if (command.StartsWith("RCPT TO:", StringComparison.Ordinal))
            {
                to.Add(Address(line));
            }
            else if (command == "DATA")
            {
                await writer.WriteLineAsync("354 Go ahead");
                var data = new StringBuilder();
                while (await reader.ReadLineAsync(_stop.Token) is { } content && content != ".")
                {
                    // A leading dot is doubled in transit.
                    data.Append(content.StartsWith("..", StringComparison.Ordinal) ? content[1..] : content).Append("\r\n");
                }
                using var raw = new MemoryStream(Encoding.ASCII.GetBytes(data.ToString()));
                using var message = await MimeMessage.LoadAsync(raw, _stop.Token);
                Messages.Enqueue(new ReceivedMail(from, [.. to], message.From.ToString(), message.Subject ?? "", message.TextBody ?? ""));
            }
            else if (command == "QUIT")
            {
                await writer.WriteLineAsync("221 Bye");
                return;
            }
            await writer.WriteLineAsync("250 OK");
        }
    }

    private static string Address(string line) => line[(line.IndexOf('<') + 1)..line.IndexOf('>')];

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }
}

public sealed record ReceivedMail(string EnvelopeFrom, IReadOnlyList<string> EnvelopeTo, string From, string Subject, string Body);
